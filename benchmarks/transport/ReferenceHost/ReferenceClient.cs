using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方客户端直接发送原生服务对象，完整响应由官方解码器消费并独立校验。</summary>
internal sealed partial class ReferenceClient : ITransportBenchmarkClient
{
    /// <summary>每个宿主固定一个业务负载，不在采样过程中重新选型。</summary>
    private readonly string _workload;

    /// <summary>每次读写服务包含的变量数量，变量图本身始终保持一千项。</summary>
    private readonly int _batchSize;

    /// <summary>客户端身份隔离事件源和动态节点，变量批次位于同一完整模型的独占区间。</summary>
    private readonly int _clientIndex, _nodeOffset;

    /// <summary>DiscoveryClient拥有真实官方传输通道，释放时关闭通道而不借用另一实现。</summary>
    private DiscoveryClient? _discovery;

    /// <summary>同一配额用于首次连接和物理断开后的新通道，恢复不能暗中放宽限制。</summary>
    private EndpointConfiguration? _configuration;

    /// <summary>原会话已接受的匿名策略在通道断开后继续使用，恢复不重新创建会话。</summary>
    private string? _anonymousPolicyId;

    /// <summary>完整令牌策略用于每次真实身份激活，不能在生命周期内回退到匿名。</summary>
    private UserTokenPolicy? _userPolicy;

    /// <summary>所选安全端点及最近一次激活挑战随原会话保留，用于跨物理通道的相同身份恢复。</summary>
    private EndpointDescription? _selectedEndpoint;

    /// <summary>每次激活后替换挑战，禁止重用旧代次的用户签名和加密输入。</summary>
    private ByteString _serverNonce;

    /// <summary>端点地址在连接时固定，关闭旧通道后仍可用于真实重连。</summary>
    private string? _endpoint;

    /// <summary>应用证书和信任配置覆盖通道及全部测量会话的生存期。</summary>
    private readonly ReferenceSecurity? _security;

    /// <summary>安全策略及模式从父进程固定，发现结果只能匹配而不能回退。</summary>
    private readonly TransportSecurity _settings;

    /// <summary>发现和会话直接比较固定的协议枚举，避免计量内格式化模式。</summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>官方证书管理器由应用持有，通道释放之后才关闭。</summary>
    private ApplicationInstance? _application;

    /// <summary>Session身份只属于本进程和当前物理连接。</summary>
    private NodeId _token;

    /// <summary>并发请求原子取得不同句柄，所有负载共用同一请求身份分配规则。</summary>
    private int _handle;

    /// <summary>节点身份在真实命名空间发现后构造，热路径不重复解析字符串。</summary>
    private NodeId[] _nodes = Array.Empty<NodeId>();

    /// <summary>错误路径的缺失身份在准备阶段固定，正文构造和完整验证仍保留在每次操作。</summary>
    private NodeId[] _missingNodes = Array.Empty<NodeId>();

    /// <summary>预先保存相同业务名称，正文校验不依赖格式化的额外分配。</summary>
    private string[] _names = Array.Empty<string>();

    /// <summary>完整浏览的唯一业务对象，不包含标准图或方法引用。</summary>
    private NodeId _values;

    /// <summary>方法归属使用实际服务器命名空间索引。</summary>
    private NodeId _calculator;

    /// <summary>方法与对象身份分别编码和验证。</summary>
    private NodeId _add;

    /// <summary>配置和发布工作负载各自在当前会话保留一项真实订阅。</summary>
    private uint _subscription;

    /// <summary>上一条已消费通知在下一次发布请求中确认，保留实际重传队列。</summary>
    private uint _sequence;

    /// <summary>独立官方会话负责断线期间的业务写入，分配仍属于完整客户端进程。</summary>
    private ReferenceClient? _recoveryWriter;

    /// <summary>最后一个未确认通知在恢复后逐字段重传校验，随后由真实Publish确认。</summary>
    private NotificationMessage? _recoveryMessage;

    /// <summary>动态节点每轮创建并删除，稳定业务身份在计量外固定。</summary>
    private NodeId[] _managedNodes = Array.Empty<NodeId>();

    /// <summary>历史来源变量与普通读写变量分离，连接后固定其真实命名空间。</summary>
    private NodeId _historyNode;

    /// <summary>生成的聚合输入直接绑定官方标准常量，普通历史路径保持空值。</summary>
    private AggregateInput? _aggregate;

    /// <summary>真实替换请求的起止时间限定修改档案时间戳，避免只检验字段非空。</summary>
    private DateTime _historyChangedFrom, _historyChangedTo;

    /// <summary>准备阶段固定事件标识，用于逐字段比较而不在计量中重复构造期望数组。</summary>
    private byte[][] _eventIds = Array.Empty<byte[]>();

    /// <summary>预期消息在准备阶段按事件位置保存，四个方向的字段校验均不重复格式化。</summary>
    private string[] _eventMessages = Array.Empty<string>();

    /// <summary>实时事件来源与触发方法按远端实际命名空间绑定。</summary>
    private NodeId _eventSource, _raiseEvents;

    /// <summary>双方使用同一业务参数，所有请求与响应由各自公开协议类型表示。</summary>
    internal ReferenceClient(string workload, int batchSize, TransportSecurity? security = null, int clientIndex = 0)
    {
        _workload = workload;
        _batchSize = batchSize;
        _clientIndex = clientIndex;
        _nodeOffset = FanoutContract.NodeOffset(workload, clientIndex, batchSize);
        _settings = security ?? TransportSecurity.None;
        _mode = _settings.Mode == "Sign" ? MessageSecurityMode.Sign
            : _settings.Mode == "SignAndEncrypt" ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.None;
        _security = _settings.IsProtected || HostingContract.UsesTls ? new ReferenceSecurity(_settings, false) : null;
    }

    /// <summary>计量外完成端点发现、选定安全通道、匿名激活及NamespaceArray读取。</summary>
    public async ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        var configuration = EndpointConfiguration.Create();
        configuration.OperationTimeout = TransportContract.OperationTimeout;
        // 大规模请求可能长于默认通道空闲期限，传输不能先于该请求预算退出。
        configuration.ChannelLifetime = Math.Max(configuration.ChannelLifetime, TransportContract.OperationTimeout);
        configuration.MaxMessageSize = TransportContract.MaximumMessageBytes;
        configuration.MaxBufferSize = TransportContract.MaximumChunkBytes;
        configuration.MaxStringLength = TransportContract.MaximumFieldBytes;
        configuration.MaxByteStringLength = TransportContract.MaximumFieldBytes;
        configuration.MaxArrayLength = TransportContract.MaximumArrayLength;
        configuration.MaxEncodingNestingLevels = TransportContract.MaximumNestingLevels;
        _configuration = configuration;
        _endpoint = endpoint;
        var telemetry = new ReferenceTelemetry();
        if (_security != null)
        {
            await _security.InitializeStoresAsync(telemetry, cancellationToken);
            _application = new ApplicationInstance(telemetry) { ApplicationName = TransportContract.ClientUri, ApplicationType = ApplicationType.Client };
            await _application.Build(TransportContract.ClientUri, TransportContract.ModelUri).AsClient()
                .AddSecurityConfiguration(_security.Identifiers, _security.StoreRoot).CreateAsync(cancellationToken);
        }
        _discovery = HostingContract.UsesTls ? await OpenBenchmarkChannelAsync(cancellationToken)
            : await DiscoveryClient.CreateAsync(new Uri(endpoint), configuration, telemetry, ct: cancellationToken);
        var endpoints = await _discovery.GetEndpointsAsync(default, cancellationToken);
        var selected = endpoints.Memory.ToArray().Single(item => item.SecurityMode == _mode && item.SecurityPolicyUri == _settings.PolicyUri
            && (!HostingContract.UsesTls || item.TransportProfileUri == (HostingContract.Scheme == "wss"
                ? Profiles.UaWssTransport : Profiles.HttpsBinaryTransport)));
        _selectedEndpoint = selected;
        var policy = selected.UserIdentityTokens.Memory.ToArray().Single(item => item.TokenType == Enum.Parse<UserTokenType>(_settings.Identity));
        _userPolicy = policy;
        _anonymousPolicyId = policy.PolicyId;
        if (_security != null)
        {
            if (_settings.IsProtected && !selected.ServerCertificate.Memory.Span.SequenceEqual(_security.PeerCertificate.RawData))
                throw new InvalidOperationException("The discovered server certificate does not match the selected identity.");
            var protectedClient = await OpenBenchmarkChannelAsync(cancellationToken);
            _discovery.Dispose();
            _discovery = protectedClient;
        }
        if (_workload == "TokenOverlap")
        {
            var previous = _discovery;
            if (_workload == "TokenOverlap")
            {
                configuration.SecurityTokenLifetime = 2000;
                configuration.OperationTimeout = 120000;
            }
            _discovery = await OpenBenchmarkChannelAsync(cancellationToken);
            previous.Dispose();
        }
        var channel = _discovery.TransportChannel;
        var nonce = RandomNumberGenerator.GetBytes(TransportContract.SessionNonceLength);
        var creation = await channel.SendRequestAsync(new CreateSessionRequest
        {
            RequestHeader = Header(),
            EndpointUrl = endpoint,
            SessionName = TransportContract.ClientUri,
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = TransportContract.ClientUri,
                ProductUri = TransportContract.ModelUri,
                ApplicationName = new LocalizedText(TransportContract.ClientUri),
                ApplicationType = ApplicationType.Client
            },
            ClientNonce = ByteString.Create(nonce),
            ClientCertificate = _security == null ? default : ByteString.Create(_security.LocalCertificate.RawData),
            RequestedSessionTimeout = TransportContract.SessionTimeout,
            MaxResponseMessageSize = TransportContract.MaximumMessageBytes
        }, cancellationToken);
        // ServiceFault 必须先报告真实拒绝状态，不能被响应强转覆盖。
        Good(creation.ResponseHeader.ServiceResult);
        var created = (CreateSessionResponse)creation;
        _token = created.AuthenticationToken;
        var user = _security == null ? (new ExtensionObject(new AnonymousIdentityToken { PolicyId = policy.PolicyId }), new SignatureData())
            : await _security.CreateUserTokenAsync(policy, created.ServerNonce, _application!.ApplicationConfiguration!, channel.MessageContext, cancellationToken);
        var activated = (ActivateSessionResponse)await channel.SendRequestAsync(new ActivateSessionRequest
        {
            ClientSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData(),
            RequestHeader = Header(),
            UserIdentityToken = user.Item1,
            UserTokenSignature = user.Item2
        }, cancellationToken);
        Good(activated.ResponseHeader.ServiceResult);
        _serverNonce = activated.ServerNonce;
        var response = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = VariableIds.Server_NamespaceArray, AttributeId = Attributes.Value },
                new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_EnabledFlag, AttributeId = Attributes.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 2) throw new InvalidOperationException("The namespace response is incomplete.");
        var value = response.Results[0];
        Good(value.StatusCode);
        var diagnostics = response.Results[1];
        Good(diagnostics.StatusCode);
        if (diagnostics.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Boolean
            || diagnostics.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
            || diagnostics.WrappedValue.GetBoolean() != TransportContract.DiagnosticsEnabled)
            throw new InvalidOperationException("The server diagnostics setting does not match the benchmark contract.");
        if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.String || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.OneDimension)
            throw new InvalidOperationException("The namespace response has the wrong type.");
        var uris = value.WrappedValue.GetStringArray().Memory.ToArray();
        var index = Array.IndexOf(uris, TransportContract.ModelUri);
        if (index <= 0 || index > ushort.MaxValue || Array.LastIndexOf(uris, TransportContract.ModelUri) != index)
            throw new InvalidOperationException("The model namespace is missing or ambiguous.");
        var ns = checked((ushort)index);
        if (FanoutContract.ModelNodeCount > TransportContract.VariableCount)
        {
            var last = FanoutContract.ModelNodeCount - 1;
            var extent = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
            {
                RequestHeader = Header(),
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId
                    { NodeId = new NodeId(TransportContract.VariableName(last), ns), AttributeId = Attributes.Value } }
            }, cancellationToken);
            Good(extent.ResponseHeader.ServiceResult);
            if (extent.Results.Count != 1 || extent.Results[0].StatusCode.Code != StatusCodes.Good.Code
                || extent.Results[0].WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
                || extent.Results[0].WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                || extent.Results[0].WrappedValue.GetDouble() != TransportContract.Value(0, last))
                throw new InvalidOperationException("The server did not install the complete fanout model.");
        }
        _nodes = new NodeId[TransportContract.VariableCount];
        _names = new string[_nodes.Length];
        for (var position = 0; position < _nodes.Length; position++)
        {
            _names[position] = TransportContract.VariableName(_nodeOffset + position);
            _nodes[position] = new NodeId(_names[position], ns);
        }
        _values = new NodeId(TransportContract.ValuesName, ns);
        if (_workload is "ReadMixed" or "WriteMixed")
        {
            _missingNodes = new NodeId[_batchSize];
            for (var position = 0; position < _missingNodes.Length; position++)
                _missingNodes[position] = new NodeId(TransportContract.MissingVariableName(position), ns);
        }
        _calculator = new NodeId(TransportContract.CalculatorName, ns);
        _add = new NodeId(TransportContract.AddName, ns);
        if (TransportContract.IsEventWorkload(_workload))
        {
            _eventSource = new NodeId(FanoutContract.OwnedName(TransportContract.EventSourceName, _clientIndex), ns);
            _raiseEvents = new NodeId(FanoutContract.OwnedName(TransportContract.RaiseEventsName, _clientIndex), ns);
            _eventMessages = new string[_workload == "EventsFiltered" ? _batchSize * 2 : _batchSize];
            for (var position = 0; position < _eventMessages.Length; position++)
                _eventMessages[position] = TransportContract.EventMessage(position, _workload);
            _subscription = await CreateSubscriptionAsync(true, cancellationToken);
            await CreateEventMonitorAsync(cancellationToken);
        }
        if (HistoryContract.IsWorkload(_workload)) await PrepareHistoryAsync(ns, cancellationToken);
        if (FileSystemContract.RequiresMount(_workload)) await PrepareFileSystemAsync(cancellationToken);
        if (ConditionContract.IsWorkload(_workload)) await PrepareConditionAsync(ns, cancellationToken);
        if (ModelContract.IsWorkload(_workload)) await PrepareModelsAsync(uris, cancellationToken);
        if (_workload == "NodeLifecycle")
        {
            _managedNodes = new NodeId[_batchSize];
            for (var position = 0; position < _managedNodes.Length; position++)
                _managedNodes[position] = new NodeId(FanoutContract.OwnedName(_names[position] + ".Dynamic", _clientIndex), ns);
        }
        if (_workload is "MonitoredItemLifecycle" or "DataChange" or "DataChangeRepublish" or "RecoveryNotifications" or "TransferRetainedOwnership" or "SessionRecovery")
            _subscription = await CreateSubscriptionAsync(_workload is "DataChange" or "DataChangeRepublish" or "RecoveryNotifications", cancellationToken);
        if (_workload is "DataChange" or "DataChangeRepublish" or "RecoveryNotifications")
        {
            await CreateMonitoredItemsAsync(MonitoringMode.Reporting, cancellationToken);
            await ConsumeChangesAsync(0, cancellationToken);
        }
        if (_workload == "RecoveryNotifications")
        {
            _recoveryWriter = new ReferenceClient("Read", _batchSize, _settings, _clientIndex);
            await _recoveryWriter.ConnectAsync(endpoint, cancellationToken);
        }
    }

    /// <summary>写入与结果核验使用同一个全局节点下标，保持多客户端分区的确定性初值。</summary>
    private double VariableValue(int iteration, int index) => TransportContract.Value(iteration, _nodeOffset + index);

    /// <summary>用官方请求和结果验证相同的命名空间切片、带错位编码的属性或诊断开关，包括返回的数组秩和时标。</summary>
    private async ValueTask ReadStandardNodeAsync(CancellationToken cancellationToken)
    {
        var item = _workload switch
        {
            "ReadNamespaceSlice" => new ReadValueId { NodeId = VariableIds.Server_NamespaceArray, AttributeId = Attributes.Value, IndexRange = "0" },
            "ReadAttributeEncoding" => new ReadValueId
            {
                NodeId = VariableIds.Server_NamespaceArray,
                AttributeId = Attributes.BrowseName,
                DataEncoding = new QualifiedName(BrowseNames.DefaultBinary)
            },
            _ => new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_EnabledFlag, AttributeId = Attributes.Value }
        };
        var response = (ReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { item }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1)
            throw new InvalidOperationException("Read returned an incomplete standard node result.");
        var result = response.Results[0];
        var value = result.WrappedValue;
        var valid = _workload switch
        {
            "ReadNamespaceSlice" => result.StatusCode == StatusCodes.Good && value.TypeInfo.BuiltInType == BuiltInType.String
                && value.TypeInfo.ValueRank == ValueRanks.OneDimension && value.GetStringArray().Span is [Namespaces.OpcUa],
            "ReadAttributeEncoding" => result.StatusCode == StatusCodes.BadDataEncodingInvalid && value.IsNull,
            _ => result.StatusCode == StatusCodes.Good && value.TypeInfo.BuiltInType == BuiltInType.Boolean
                && value.TypeInfo.ValueRank == ValueRanks.Scalar && value.GetBoolean() == TransportContract.DiagnosticsEnabled
        };
        if (!valid || result.SourceTimestamp != default || result.ServerTimestamp != default)
            throw new InvalidOperationException("Read did not preserve the standard node value, status and timestamps.");
    }

    /// <summary>官方同一请求消费相同标准节点及属性，返回的独占数组和标量全部参与核验。</summary>
    private async ValueTask ReadStandardObjectsAsync(CancellationToken cancellationToken)
    {
        var response = (ReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = VariableIds.Server_ServerArray, AttributeId = Attributes.Value },
            new ReadValueId { NodeId = VariableIds.Server_NamespaceArray, AttributeId = Attributes.Value },
            new ReadValueId { NodeId = VariableIds.Server_ServerDiagnostics_EnabledFlag, AttributeId = Attributes.Value },
            new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.NodeClass },
            new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.BrowseName }
        }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 5) throw new InvalidOperationException("The standard object response is incomplete.");
        var values = response.Results;
        foreach (var value in values)
        {
            Good(value.StatusCode);
            if (value.SourceTimestamp != default || value.ServerTimestamp != default)
                throw new InvalidOperationException("The standard object response contains unrequested timestamps.");
        }
        var servers = values[0].WrappedValue;
        var namespaces = values[1].WrappedValue;
        var flag = values[2].WrappedValue;
        var nodeClass = values[3].WrappedValue;
        var name = values[4].WrappedValue;
        if (servers.TypeInfo.BuiltInType != BuiltInType.String || servers.TypeInfo.ValueRank != ValueRanks.OneDimension
            || servers.GetStringArray().Count == 0
            || servers.GetStringArray()[0] != TransportContract.ServerUri
            || namespaces.TypeInfo.BuiltInType != BuiltInType.String || namespaces.TypeInfo.ValueRank != ValueRanks.OneDimension
            || namespaces.GetStringArray().Count < 2
            || namespaces.GetStringArray()[0] != Namespaces.OpcUa
            || !namespaces.GetStringArray().Span.Contains(TransportContract.ModelUri)
            || flag.TypeInfo.BuiltInType != BuiltInType.Boolean || flag.TypeInfo.ValueRank != ValueRanks.Scalar
            || flag.GetBoolean() != TransportContract.DiagnosticsEnabled
            || nodeClass.TypeInfo.BuiltInType != BuiltInType.Int32 || nodeClass.TypeInfo.ValueRank != ValueRanks.Scalar
            || nodeClass.GetInt32() != (int)NodeClass.Object
            || name.TypeInfo.BuiltInType != BuiltInType.QualifiedName || name.TypeInfo.ValueRank != ValueRanks.Scalar
            || name.GetQualifiedName() != new QualifiedName("Server"))
            throw new InvalidOperationException("The standard object response changed its identity, type or value.");
    }

    /// <summary>构造和提交完整原生请求，并逐项检查状态、类型、数值和约定时标。</summary>
    public async ValueTask InvokeAsync(int iteration, CancellationToken cancellationToken)
    {
        _faultPending = FaultContract.Enabled || _workload == "HostingRecovery";
        if (_faultPending) await PrepareFaultControlAsync(cancellationToken);
        if (_workload is not ("SubscriptionLifecycle" or "MonitoredItemLifecycle" or "SessionLifecycle" or "SessionReactivation"
                or "SessionExpiration" or "AuthenticationGeneration" or "SessionShared4" or "SessionShared16" or "HostingLifecycle")
            && !HistoryContract.IsWorkload(_workload) && !MonitorContract.IsWorkload(_workload)
            && !ModelContract.IsWorkload(_workload) && !ConditionContract.IsWorkload(_workload) && !FileSystemContract.IsWorkload(_workload))
            await InjectFaultAsync(cancellationToken);
        if (PersistenceContract.IsWorkload(_workload))
            await PersistenceRestartAsync(iteration, cancellationToken);
        else if (MonitorContract.IsWorkload(_workload))
            await MonitorWorkloadAsync(iteration, cancellationToken);
        else if (SecurityContract.IsWorkload(_workload))
            await SecurityWorkloadAsync(iteration, cancellationToken);
        else if (ModelContract.IsWorkload(_workload))
            await ModelWorkloadAsync(iteration, cancellationToken);
        else if (ChannelContract.IsWorkload(_workload))
            await ChannelWorkloadAsync(iteration, cancellationToken);
        else if (ConditionContract.IsWorkload(_workload))
            await ConditionLifecycleAsync(cancellationToken);
        else if (_workload == "FileDirectoryLifecycle")
            await FileDirectoryAsync(iteration, cancellationToken);
        else if (FileSystemContract.IsWorkload(_workload))
            await FileStreamAsync(iteration, cancellationToken);
        else if (LiveAggregateContract.IsWorkload(_workload))
            await LiveAggregateAsync(cancellationToken);
        else if (TransportContract.IsEventWorkload(_workload))
        {
            await ReportEventsAsync(iteration, cancellationToken);
            await ConsumeEventsAsync(iteration, cancellationToken);
        }
        else if (HistoryContract.IsMutation(_workload))
            await HistoryMutationAsync(iteration, cancellationToken);
        else if (HistoryContract.IsWorkload(_workload))
            await ReadHistoryAsync(cancellationToken);
        else if (_workload is "Browse" or "BrowsePaged")
            await BrowseAsync(cancellationToken);
        else if (_workload == "Translate")
            await TranslateAsync(cancellationToken);
        else if (_workload == "RegisterRead")
            await RegisterReadAsync(cancellationToken);
        else if (TransportContract.IsQueryWorkload(_workload) || TransportContract.IsDiscoveryRefusal(_workload))
            await VerifyServiceRefusalAsync(cancellationToken);
        else if (_workload == "Call")
            await CallAsync(iteration, cancellationToken);
        else if (_workload is "FindServers" or "GetEndpoints")
            await DiscoverAsync(cancellationToken);
        else if (_workload is "SessionLifecycle" or "SessionReactivation" or "SessionExpiration" or "AuthenticationGeneration")
            await SessionLifecycleAsync(cancellationToken);
        else if (_workload is "SessionShared4" or "SessionShared16" or "HostingLifecycle")
        {
            var operations = new Task[_workload == "SessionShared16" ? 16 : 4];
            var start = 0;
            if (_faultPending)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                operations[0] = SessionLifecycleAsync(cancellationToken, ready).AsTask();
                await Task.WhenAny(ready.Task, operations[0]);
                if (!ready.Task.IsCompletedSuccessfully) await operations[0];
                start = 1;
            }
            for (var index = start; index < operations.Length; index++)
                operations[index] = SessionLifecycleAsync(cancellationToken).AsTask();
            await Task.WhenAll(operations);
        }
        else if (_workload == "SessionRecovery")
            await RecoverDisconnectedSessionAsync(cancellationToken);
        else if (_workload == "RecoveryNotifications")
            await RecoverNotificationsAsync(iteration, cancellationToken);
        else if (_workload == "ChannelLifecycle")
            await ChannelLifecycleAsync(cancellationToken);
        else if (_workload == "CancelUnmatched")
        {
            var response = (CancelResponse)await _discovery!.TransportChannel.SendRequestAsync(new CancelRequest
            { RequestHeader = Header(), RequestHandle = uint.MaxValue }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.CancelCount != 0) throw new InvalidOperationException("Cancel matched an unexpected request.");
            await ReadValuesAsync(0, 0, cancellationToken);
        }
        else if (_workload == "TransferRetainedOwnership")
            await VerifyTransferOwnershipAsync(iteration, cancellationToken);
        else if (_workload == "ReadMixed")
            await ReadMixedAsync(cancellationToken);
        else if (_workload is "ReadNamespaceSlice" or "ReadAttributeEncoding" or "ReadDiagnosticsFlag")
            await ReadStandardNodeAsync(cancellationToken);
        else if (_workload == "StandardObjects")
            await ReadStandardObjectsAsync(cancellationToken);
        else if (_workload == "WriteMixed")
            await WriteMixedAsync(iteration, cancellationToken);
        else if (_workload is "ReadConcurrent4" or "ReadConcurrent16")
            await ReadConcurrentAsync(cancellationToken);
        else if (_workload == "SubscriptionLifecycle")
            await SubscriptionLifecycleAsync(cancellationToken);
        else if (_workload == "MonitoredItemLifecycle")
            await MonitoredItemLifecycleAsync(cancellationToken);
        else if (_workload == "NodeLifecycle")
            await NodeLifecycleAsync(iteration, cancellationToken);
        else if (_workload is "DataChange" or "DataChangeRepublish")
        {
            var writes = new WriteValue[_batchSize];
            for (var index = 0; index < writes.Length; index++)
                writes[index] = new WriteValue
                {
                    NodeId = _nodes[index],
                    AttributeId = Attributes.Value,
                    Value = new DataValue(Variant.From(VariableValue(iteration + 1, index)))
                };
            var response = (WriteResponse)await _discovery!.TransportChannel.SendRequestAsync(new WriteRequest
            { RequestHeader = Header(), NodesToWrite = writes }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _batchSize);
            await ConsumeChangesAsync(iteration + 1, cancellationToken);
        }
        else
        {
            var channel = _discovery!.TransportChannel;
            if (_workload is "WriteRead" or "HostingMixed" or "HostingRecovery")
            {
                var writes = new WriteValue[_batchSize];
                for (var index = 0; index < writes.Length; index++)
                    writes[index] = new WriteValue
                    {
                        NodeId = _nodes[index],
                        AttributeId = Attributes.Value,
                        Value = new DataValue(Variant.From(VariableValue(iteration, index)))
                    };
                var response = (WriteResponse)await channel.SendRequestAsync(new WriteRequest { RequestHeader = Header(), NodesToWrite = writes }, cancellationToken);
                Good(response.ResponseHeader.ServiceResult);
                if (response.Results.Count != _batchSize) throw new InvalidOperationException("Write returned an incomplete batch.");
                foreach (var status in response.Results) Good(status);
            }
            await ReadValuesAsync(_workload is "WriteRead" or "HostingMixed" or "HostingRecovery" ? iteration : 0, 0, cancellationToken);
            if (_workload is "HostingMixed" or "HostingRecovery")
            {
                await CallAsync(iteration, cancellationToken);
                var reads = new Task[4];
                for (var index = 0; index < reads.Length; index++) reads[index] = ReadValuesAsync(iteration, 0, cancellationToken).AsTask();
                await Task.WhenAll(reads);
            }
        }
    }

    /// <summary>官方读取相同的成功和失败位置，完整检查原生响应后再次验证原会话正常读取。</summary>
    private async ValueTask ReadMixedAsync(CancellationToken cancellationToken)
    {
        var reads = new ReadValueId[_batchSize * TransportContract.MixedResultWidth];
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            reads[start + TransportContract.MixedValueOffset] = new ReadValueId { NodeId = _nodes[index], AttributeId = Attributes.Value };
            reads[start + TransportContract.MixedMissingOffset] = new ReadValueId { NodeId = _missingNodes[index], AttributeId = Attributes.Value };
            reads[start + TransportContract.MixedInvalidOffset] = new ReadValueId { NodeId = _nodes[index], AttributeId = Attributes.Executable };
        }
        var response = (ReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = reads
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != reads.Length) throw new InvalidOperationException("Mixed Read returned an incomplete batch.");
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            var value = response.Results[start + TransportContract.MixedValueOffset];
            Good(value.StatusCode);
            if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                || value.WrappedValue.GetDouble() != VariableValue(0, index) || value.SourceTimestamp != default || value.ServerTimestamp != default)
                throw new InvalidOperationException("Mixed Read did not preserve its successful value.");
            RequireReadError(response.Results[start + TransportContract.MixedMissingOffset], StatusCodes.BadNodeIdUnknown);
            RequireReadError(response.Results[start + TransportContract.MixedInvalidOffset], StatusCodes.BadAttributeIdInvalid);
        }
        await ReadValuesAsync(0, 0, cancellationToken);
    }

    /// <summary>官方写入同时包含成功、缺失节点和类型拒绝，随后读回全部成功值确认副作用边界。</summary>
    private async ValueTask WriteMixedAsync(int iteration, CancellationToken cancellationToken)
    {
        var writes = new WriteValue[_batchSize * TransportContract.MixedResultWidth];
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            var value = new DataValue(Variant.From(VariableValue(iteration + 1, index)));
            writes[start + TransportContract.MixedValueOffset] = new WriteValue { NodeId = _nodes[index], AttributeId = Attributes.Value, Value = value };
            writes[start + TransportContract.MixedMissingOffset] = new WriteValue { NodeId = _missingNodes[index], AttributeId = Attributes.Value, Value = value };
            writes[start + TransportContract.MixedInvalidOffset] = new WriteValue
            {
                NodeId = _nodes[index],
                AttributeId = Attributes.Value,
                Value = new DataValue(Variant.From(_names[index]))
            };
        }
        var response = (WriteResponse)await _discovery!.TransportChannel.SendRequestAsync(new WriteRequest
        {
            RequestHeader = Header(),
            NodesToWrite = writes
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != writes.Length) throw new InvalidOperationException("Mixed Write returned an incomplete batch.");
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            if (response.Results[start + TransportContract.MixedValueOffset].Code != StatusCodes.Good.Code
                || response.Results[start + TransportContract.MixedMissingOffset].Code != StatusCodes.BadNodeIdUnknown.Code
                || response.Results[start + TransportContract.MixedInvalidOffset].Code != StatusCodes.BadTypeMismatch.Code)
                throw new InvalidOperationException("Mixed Write did not preserve every operation status.");
        }
        await ReadValuesAsync(iteration + 1, 0, cancellationToken);
    }

    /// <summary>错误项必须保留准确状态、空正文和空时间戳，不能用仅检查Bad大类替代。</summary>
    private static void RequireReadError(DataValue value, StatusCode status)
    {
        if (value.StatusCode.Code != status.Code || !value.WrappedValue.IsNull
            || value.SourceTimestamp != default || value.ServerTimestamp != default)
            throw new InvalidOperationException("Mixed Read returned an incorrect error value.");
    }

    /// <summary>官方通道并发提交同规模但不同起点的请求，每个响应单独校验后汇合，下一轮不借用前轮在途状态。</summary>
    private async ValueTask ReadConcurrentAsync(CancellationToken cancellationToken)
    {
        var pending = new Task[TransportContract.ReadConcurrency(_workload)];
        for (var lane = 0; lane < pending.Length; lane++)
            pending[lane] = ReadValuesAsync(0, lane, cancellationToken).AsTask();
        await Task.WhenAll(pending);
    }

    /// <summary>原生Read请求按分支起点取节点，完整结果必须保持该分支的身份、位置、数值和时标。</summary>
    private async ValueTask ReadValuesAsync(int iteration, int offset, CancellationToken cancellationToken)
    {
        var reads = new ReadValueId[_batchSize];
        for (var index = 0; index < reads.Length; index++)
        {
            var nodeIndex = index + offset;
            if (nodeIndex >= _nodes.Length) nodeIndex -= _nodes.Length;
            reads[index] = new ReadValueId { NodeId = _nodes[nodeIndex], AttributeId = Attributes.Value };
        }
        var result = (ReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = reads
        }, cancellationToken);
        Good(result.ResponseHeader.ServiceResult);
        if (result.Results.Count != _batchSize) throw new InvalidOperationException("Read returned an incomplete batch.");
        for (var index = 0; index < result.Results.Count; index++)
        {
            var nodeIndex = index + offset;
            if (nodeIndex >= _nodes.Length) nodeIndex -= _nodes.Length;
            var value = result.Results[index];
            Good(value.StatusCode);
            if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                || value.WrappedValue.GetDouble() != VariableValue(iteration, nodeIndex)
                || value.SourceTimestamp != default || value.ServerTimestamp != default)
                throw new InvalidOperationException("Read did not preserve the complete expected scalar and timestamp contract.");
        }
    }

    /// <summary>用官方标准历史更新创建相同独立向量，计量前检查每个样本确实提交。</summary>
    private async ValueTask PrepareHistoryAsync(ushort ns, CancellationToken cancellationToken)
    {
        if (HistoryContract.IsEvent(_workload))
        {
            await PrepareEventHistoryAsync(ns, cancellationToken);
            return;
        }
        if (_workload.StartsWith("Aggregate.", StringComparison.Ordinal))
            _aggregate = AggregateInputs.Get(_workload.Substring("Aggregate.".Length));
        _historyNode = new NodeId(_aggregate == null ? HistoryContract.NodeName : HistoryContract.AggregateNodeName, ns);
        if (HistoryContract.IsMutation(_workload)) return;
        var values = new DataValue[_aggregate == null ? HistoryContract.SampleCount : HistoryContract.AggregateSampleCount];
        for (var index = 0; index < values.Length; index++)
            values[index] = new DataValue(_aggregate == null ? Variant.From(HistoryContract.Value(index)) : Variant.From(index * 2),
                StatusCodes.Good, HistoryContract.Origin.AddSeconds(_aggregate == null ? index : index * 2), HistoryContract.Origin);
        var response = (HistoryUpdateResponse)await _discovery!.TransportChannel.SendRequestAsync(new HistoryUpdateRequest
        {
            RequestHeader = Header(),
            HistoryUpdateDetails = new[] { new ExtensionObject(new UpdateDataDetails
                { NodeId = _historyNode, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = values }) }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1 || response.Results[0].StatusCode.Code != StatusCodes.Good.Code || response.Results[0].OperationResults.Count != values.Length)
            throw new InvalidOperationException("HistoryUpdate did not commit the complete source vector.");
        foreach (var status in response.Results[0].OperationResults)
            if (status.Code != StatusCodes.Good.Code && status.Code != StatusCodes.GoodEntryInserted.Code)
                throw new InvalidOperationException("HistoryUpdate rejected a source sample.");
        if (HistoryContract.IsModified(_workload))
        {
            var cleared = (HistoryUpdateResponse)await _discovery.TransportChannel.SendRequestAsync(new HistoryUpdateRequest
            {
                RequestHeader = Header(),
                HistoryUpdateDetails = new[] { new ExtensionObject(new DeleteRawModifiedDetails
                    { NodeId = _historyNode, IsDeleteModified = true, StartTime = HistoryContract.Origin,
                        EndTime = HistoryContract.Origin.AddSeconds(HistoryContract.SampleCount) }) }
            }, cancellationToken);
            Good(cleared.ResponseHeader.ServiceResult);
            if (cleared.Results.Count != 1 || cleared.Results[0].StatusCode.Code != StatusCodes.Good.Code && cleared.Results[0].StatusCode.Code != StatusCodes.BadNoData.Code)
                throw new InvalidOperationException("History preparation did not clear the initial audit records.");
            for (var index = 0; index < values.Length; index++)
                values[index] = new DataValue(Variant.From(HistoryContract.Value(index) + 1), StatusCodes.Good,
                    HistoryContract.Origin.AddSeconds(index), HistoryContract.Origin);
            _historyChangedFrom = DateTime.UtcNow;
            var replaced = (HistoryUpdateResponse)await _discovery.TransportChannel.SendRequestAsync(new HistoryUpdateRequest
            {
                RequestHeader = Header(),
                HistoryUpdateDetails = new[] { new ExtensionObject(new UpdateDataDetails
                    { NodeId = _historyNode, PerformInsertReplace = PerformUpdateType.Replace, UpdateValues = values }) }
            }, cancellationToken);
            _historyChangedTo = DateTime.UtcNow;
            Good(replaced.ResponseHeader.ServiceResult);
            if (replaced.Results.Count != 1 || replaced.Results[0].StatusCode.Code != StatusCodes.Good.Code
                || replaced.Results[0].OperationResults.Count != values.Length)
                throw new InvalidOperationException("History replacement did not commit the complete source vector.");
            foreach (var status in replaced.Results[0].OperationResults)
                if (status.Code != StatusCodes.Good.Code && status.Code != StatusCodes.GoodEntryReplaced.Code)
                    throw new InvalidOperationException("History replacement rejected a source sample.");
        }
    }

    /// <summary>每个计量操作经官方服务更新、读回并清理，归档数量在预热与采样期间保持有界。</summary>
    private async ValueTask HistoryMutationAsync(int iteration, CancellationToken cancellationToken)
    {
        var workload = HistoryContract.MutationWorkload(_workload);
        var insert = workload == "HistoryInsertLifecycle";
        var upsert = workload == "HistoryUpsertLifecycle";
        var deleting = workload is "HistoryDeleteAtTimeLifecycle" or "HistoryDeleteRangeLifecycle";
        var values = new DataValue[_batchSize];
        for (var index = 0; index < values.Length; index++)
            values[index] = new DataValue(Variant.From(VariableValue(iteration, index)), StatusCodes.Good,
                HistoryContract.Origin.AddSeconds(index), HistoryContract.Origin);
        var existing = insert ? 0 : upsert ? _batchSize / 2 : _batchSize;
        if (existing > 0)
        {
            await UpdateHistoryDataAsync(existing == values.Length ? values : values.AsSpan(0, existing).ToArray(), PerformUpdateType.Insert, 0, cancellationToken);
            await DeleteHistoryRangeAsync(true, true, cancellationToken);
        }
        await InjectFaultAsync(cancellationToken);
        if (deleting)
        {
            if (workload == "HistoryDeleteAtTimeLifecycle")
            {
                var times = new DateTimeUtc[_batchSize];
                for (var index = 0; index < times.Length; index++) times[index] = HistoryContract.Origin.AddSeconds(index);
                var result = await SendHistoryUpdateAsync(new DeleteAtTimeDetails { NodeId = _historyNode, ReqTimes = times }, cancellationToken);
                if (result.StatusCode.Code != StatusCodes.Good.Code) throw new InvalidOperationException("History deletion failed.");
                RequireStatuses(result.OperationResults, _batchSize);
            }
            else await DeleteHistoryRangeAsync(false, false, cancellationToken);
            await VerifyHistoryEmptyAsync(false, cancellationToken);
            await VerifyHistoryDeletedAsync(iteration, cancellationToken);
        }
        else
        {
            if (!insert)
                for (var index = 0; index < values.Length; index++)
                    values[index] = new DataValue(Variant.From(VariableValue(iteration, index) + 0.5), StatusCodes.Good,
                        HistoryContract.Origin.AddSeconds(index), HistoryContract.Origin);
            await UpdateHistoryDataAsync(values, insert ? PerformUpdateType.Insert : upsert ? PerformUpdateType.Update : PerformUpdateType.Replace,
                existing, cancellationToken);
            var clearModified = workload == "HistoryDeleteModifiedLifecycle";
            if (clearModified) await DeleteHistoryRangeAsync(true, false, cancellationToken);
            await VerifyHistoryUpdatedAsync(iteration, !insert, clearModified ? 0 : existing, cancellationToken);
            await DeleteHistoryRangeAsync(false, false, cancellationToken);
        }
        await DeleteHistoryRangeAsync(true, false, cancellationToken);
        await VerifyHistoryEmptyAsync(false, cancellationToken);
        await VerifyHistoryEmptyAsync(true, cancellationToken);
    }

    /// <summary>官方请求通道完整编码历史更新，结果保持原始逐值状态供模式校验。</summary>
    private async ValueTask<HistoryUpdateResult> SendHistoryUpdateAsync(HistoryUpdateDetails details, CancellationToken cancellationToken)
    {
        var response = (HistoryUpdateResponse)await _discovery!.TransportChannel.SendRequestAsync(new HistoryUpdateRequest
        { RequestHeader = Header(), HistoryUpdateDetails = new[] { new ExtensionObject(details) } }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("HistoryUpdate returned an incomplete node result.");
        return response.Results[0];
    }

    /// <summary>逐值区别插入和替换结果；混合Upsert中缺失点和原有点分别核对。</summary>
    private async ValueTask UpdateHistoryDataAsync(DataValue[] values, PerformUpdateType mode, int existing, CancellationToken cancellationToken)
    {
        var result = await SendHistoryUpdateAsync(new UpdateDataDetails
        {
            NodeId = _historyNode,
            PerformInsertReplace = mode,
            UpdateValues = values
        }, cancellationToken);
        if (result.StatusCode.Code != StatusCodes.Good.Code || result.OperationResults.Count != values.Length)
            throw new InvalidOperationException("History update returned an incomplete value result.");
        for (var index = 0; index < values.Length; index++)
        {
            var expected = mode == PerformUpdateType.Replace || mode == PerformUpdateType.Update && index < existing
                ? StatusCodes.GoodEntryReplaced : StatusCodes.GoodEntryInserted;
            var status = result.OperationResults[index];
            if (status.Code != expected.Code && (mode == PerformUpdateType.Update || status.Code != StatusCodes.Good.Code))
                throw new InvalidOperationException("History update changed the per-value insert or replace result.");
        }
    }

    /// <summary>使用标准范围删除释放当前值或审计流；只有准备时清理插入日志允许空结果。</summary>
    private async ValueTask DeleteHistoryRangeAsync(bool modified, bool allowEmpty, CancellationToken cancellationToken)
    {
        var result = await SendHistoryUpdateAsync(new DeleteRawModifiedDetails
        {
            NodeId = _historyNode,
            IsDeleteModified = modified,
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize)
        }, cancellationToken);
        if (result.StatusCode.Code != StatusCodes.Good.Code && (!allowEmpty || result.StatusCode.Code != StatusCodes.GoodNoData.Code && result.StatusCode.Code != StatusCodes.BadNoData.Code))
            throw new InvalidOperationException("History range deletion failed.");
        if (result.OperationResults.Count > 0)
        {
            if (result.OperationResults.Count != 1) throw new InvalidOperationException("History range deletion returned extra statuses.");
            var status = result.OperationResults[0];
            if (status.Code != StatusCodes.Good.Code && (!allowEmpty || status.Code != StatusCodes.GoodNoData.Code && status.Code != StatusCodes.BadNoData.Code))
                throw new InvalidOperationException("History range deletion did not remove its values.");
        }
    }

    /// <summary>读取全部当前值并逐位比较ExtraData，修改档案删除必须清除原有标记而保留当前数据。</summary>
    private async ValueTask VerifyHistoryUpdatedAsync(int iteration, bool changed, int archived, CancellationToken cancellationToken)
    {
        var result = await ReadHistoryPageAsync(new ExtensionObject(new ReadRawModifiedDetails
        { StartTime = HistoryContract.Origin, EndTime = HistoryContract.Origin.AddSeconds(_batchSize), NumValuesPerNode = (uint)_batchSize }),
            ByteString.Empty, false, cancellationToken);
        if (result.StatusCode.Code != StatusCodes.Good.Code || !result.ContinuationPoint.IsEmpty
            || !result.HistoryData.TryGetValue<HistoryData>(out var data) || data.DataValues.Count != _batchSize)
            throw new InvalidOperationException("History update verification returned an incomplete range.");
        for (var index = 0; index < data.DataValues.Count; index++)
        {
            var value = data.DataValues[index];
            var expected = index < archived ? StatusCodes.Good.WithAggregateBits(AggregateBits.ExtraData) : StatusCodes.Good;
            if (value.StatusCode.Code != expected.Code || value.SourceTimestamp != HistoryContract.Origin.AddSeconds(index)
                || value.ServerTimestamp != HistoryContract.Origin || value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
                || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                || value.WrappedValue.GetDouble() != VariableValue(iteration, index) + (changed ? 0.5 : 0))
                throw new InvalidOperationException("History update verification changed value, time or modification flags.");
        }
    }

    /// <summary>删除旧值和Delete修改信息必须按位置一一对应，当前流为空不能替代此断言。</summary>
    private async ValueTask VerifyHistoryDeletedAsync(int iteration, CancellationToken cancellationToken)
    {
        var result = await ReadHistoryPageAsync(new ExtensionObject(new ReadRawModifiedDetails
        {
            IsReadModified = true,
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize),
            NumValuesPerNode = (uint)_batchSize
        }),
            ByteString.Empty, false, cancellationToken);
        if (result.StatusCode.Code != StatusCodes.Good.Code || !result.ContinuationPoint.IsEmpty
            || !result.HistoryData.TryGetValue<HistoryModifiedData>(out var data)
            || data.DataValues.Count != _batchSize || data.ModificationInfos.Count != _batchSize)
            throw new InvalidOperationException("History deletion lost its audit records.");
        for (var index = 0; index < data.DataValues.Count; index++)
        {
            var value = data.DataValues[index];
            if (data.ModificationInfos[index].UpdateType != HistoryUpdateType.Delete || data.ModificationInfos[index].ModificationTime <= HistoryContract.Origin
                || value.SourceTimestamp != HistoryContract.Origin.AddSeconds(index) || value.ServerTimestamp != HistoryContract.Origin
                || value.StatusCode.Code != StatusCodes.Good.Code || value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
                || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar || value.WrappedValue.GetDouble() != VariableValue(iteration, index))
                throw new InvalidOperationException("History deletion changed a prior value or its audit association.");
        }
    }

    /// <summary>操作结束分别确认当前流与审计流为空且没有续点，防止后续迭代状态串扰。</summary>
    private async ValueTask VerifyHistoryEmptyAsync(bool modified, CancellationToken cancellationToken)
    {
        var result = await ReadHistoryPageAsync(new ExtensionObject(new ReadRawModifiedDetails
        {
            IsReadModified = modified,
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize),
            NumValuesPerNode = (uint)_batchSize
        }),
            ByteString.Empty, false, cancellationToken);
        var empty = modified ? result.HistoryData.TryGetValue<HistoryModifiedData>(out var prior)
                && prior.DataValues.Count == 0 && prior.ModificationInfos.Count == 0
            : result.HistoryData.TryGetValue<HistoryData>(out var raw) && raw.DataValues.Count == 0;
        if (result.StatusCode.Code != StatusCodes.GoodNoData.Code || !result.ContinuationPoint.IsEmpty || !empty)
            throw new InvalidOperationException("History cleanup left data or continuation state behind.");
    }

    /// <summary>官方历史服务逐位核对品质；原始精确值允许信息类型位缺省，聚合仍要求完整标志一致。</summary>
    private async ValueTask ReadHistoryAsync(CancellationToken cancellationToken)
    {
        if (HistoryContract.IsEvent(_workload))
        {
            await ReadEventHistoryAsync(cancellationToken);
            return;
        }
        var channel = _discovery!.TransportChannel;
        if (_aggregate is { } aggregate)
        {
            var response = (HistoryReadResponse)await channel.SendRequestAsync(new HistoryReadRequest
            {
                RequestHeader = Header(),
                TimestampsToReturn = TimestampsToReturn.Both,
                HistoryReadDetails = new ExtensionObject(new ReadProcessedDetails
                {
                    StartTime = HistoryContract.Origin,
                    EndTime = HistoryContract.Origin.AddMilliseconds(HistoryContract.AggregateInterval),
                    ProcessingInterval = HistoryContract.AggregateInterval,
                    AggregateType = new[] { aggregate.Function },
                    AggregateConfiguration = new AggregateConfiguration
                    {
                        UseServerCapabilitiesDefaults = false,
                        TreatUncertainAsBad = true,
                        PercentDataBad = 100,
                        PercentDataGood = 100
                    }
                }),
                NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results.Count != 1 || response.Results[0].StatusCode.Code != StatusCodes.Good.Code
                || !response.Results[0].ContinuationPoint.IsEmpty
                || !response.Results[0].HistoryData.TryGetValue<HistoryData>(out var data) || data.DataValues.Count != 1)
                throw new InvalidOperationException("Aggregate returned an incomplete history result.");
            var value = data.DataValues[0];
            var variant = value.WrappedValue;
            if (variant.TypeInfo.ValueRank != ValueRanks.Scalar || variant.TypeInfo.BuiltInType != aggregate.Type
                || value.StatusCode.Code != aggregate.Status.Code || value.SourceTimestamp != HistoryContract.Origin.AddMilliseconds(aggregate.Milliseconds))
                throw new InvalidOperationException("Aggregate changed its expected type, quality or source time.");
            var number = aggregate.Type switch { BuiltInType.Int32 => variant.GetInt32(), BuiltInType.StatusCode => variant.GetStatusCode().Code, _ => variant.GetDouble() };
            if (!double.IsFinite(number) || Math.Abs(number - aggregate.Value) > 1e-12)
                throw new InvalidOperationException("Aggregate changed its expected numeric value.");
            return;
        }
        if (_workload is "HistoryAtTime" or "HistoryAtTimeExact" or "HistoryAtTimeMixed")
        {
            var times = new DateTimeUtc[_batchSize];
            for (var index = 0; index < times.Length; index++)
                times[index] = HistoryContract.Origin.AddMilliseconds(HistoryContract.TimeOffsetMilliseconds(_workload, index));
            var response = (HistoryReadResponse)await channel.SendRequestAsync(new HistoryReadRequest
            {
                RequestHeader = Header(),
                TimestampsToReturn = TimestampsToReturn.Both,
                HistoryReadDetails = new ExtensionObject(new ReadAtTimeDetails { ReqTimes = times, UseSimpleBounds = true }),
                NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results.Count != 1 || response.Results[0].StatusCode.Code != StatusCodes.Good.Code || !response.Results[0].ContinuationPoint.IsEmpty
                || !response.Results[0].HistoryData.TryGetValue<HistoryData>(out var data) || data.DataValues.Count != times.Length)
                throw new InvalidOperationException("At-time history returned an incomplete result.");
            for (var index = 0; index < data.DataValues.Count; index++)
            {
                var value = data.DataValues[index];
                var offset = HistoryContract.TimeOffsetMilliseconds(_workload, index);
                if (value.SourceTimestamp != times[index]) throw new InvalidOperationException("At-time history changed request ordering or source time.");
                if (offset < 0)
                {
                    if (value.StatusCode.Code != StatusCodes.BadNoData.Code || !value.WrappedValue.IsNull
                        || value.ServerTimestamp != default && value.ServerTimestamp != times[index])
                        throw new InvalidOperationException("At-time history changed the missing-value contract.");
                }
                else
                {
                    var exact = offset % 1000 == 0;
                    var rawInfo = StatusCodes.Good.WithAggregateBits(AggregateBits.Raw).Code;
                    var status = exact ? value.StatusCode.Code & ~rawInfo : value.StatusCode.Code;
                    var expected = exact ? StatusCodes.Good.Code : StatusCodes.Good.WithAggregateBits(AggregateBits.Interpolated).Code;
                    if (status != expected || value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
                        || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar || value.WrappedValue.GetDouble() != offset / 500.0)
                        throw new InvalidOperationException($"At-time history changed type, value or quality: offset={offset}; status={value.StatusCode.Code:X8}; value={value.WrappedValue}.");
                }
            }
            return;
        }
        if (_workload is "HistoryRelease" or "HistoryReuse")
        {
            await HistoryContinuationAsync(cancellationToken);
            return;
        }
        var reverse = _workload is "HistoryReverse" or "HistoryPagedReverse" or "HistoryBoundsReverse"
            or "HistoryModifiedReverse" or "HistoryModifiedPagedReverse";
        var bounds = _workload is "HistoryBounds" or "HistoryBoundsReverse";
        var modified = HistoryContract.IsModified(_workload);
        var total = _batchSize + (bounds ? 1 : 0);
        var details = new ExtensionObject(new ReadRawModifiedDetails
        {
            StartTime = HistoryContract.Origin.AddSeconds(bounds ? (reverse ? _batchSize - 0.25 : 0.25) : reverse ? _batchSize - 1 : 0),
            EndTime = HistoryContract.Origin.AddSeconds(bounds ? (reverse ? 0.25 : _batchSize - 0.25) : reverse ? -1 : _batchSize),
            IsReadModified = modified,
            ReturnBounds = bounds,
            NumValuesPerNode = _workload is "HistoryPaged" or "HistoryPagedReverse" or "HistoryModifiedPaged" or "HistoryModifiedPagedReverse"
                ? HistoryContract.PageSize : (uint)total
        });
        var point = ByteString.Empty;
        var count = 0;
        do
        {
            var result = await ReadHistoryPageAsync(details, point, false, cancellationToken);
            Good(result.StatusCode);
            result.HistoryData.TryGetValue<HistoryData>(out var raw);
            result.HistoryData.TryGetValue<HistoryModifiedData>(out var prior);
            var values = raw != null ? raw.DataValues : prior != null ? prior.DataValues : default;
            if (values.Count == 0 || count + values.Count > total || modified != (prior != null)
                || modified && prior!.ModificationInfos.Count != values.Count)
                throw new InvalidOperationException("Raw history returned an empty or oversized page.");
            var pageIndex = 0;
            foreach (var value in values)
            {
                var index = reverse ? total - count - 1 : count;
                if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                    || value.WrappedValue.GetDouble() != HistoryContract.Value(index) || value.SourceTimestamp != HistoryContract.Origin.AddSeconds(index)
                    || value.ServerTimestamp != HistoryContract.Origin || value.StatusCode.Code != StatusCodes.Good.Code)
                    throw new InvalidOperationException("Raw history changed value, order, time or quality.");
                if (modified && (prior!.ModificationInfos[pageIndex].UpdateType != HistoryUpdateType.Replace
                    || prior.ModificationInfos[pageIndex].ModificationTime < _historyChangedFrom
                    || prior.ModificationInfos[pageIndex].ModificationTime > _historyChangedTo))
                    throw new InvalidOperationException("Modified history changed audit metadata or its association with an old value.");
                count++;
                pageIndex++;
            }
            point = result.ContinuationPoint;
            await InjectFaultAsync(cancellationToken);
            if (!point.IsEmpty && count >= total) throw new InvalidOperationException("Raw history retained an unexpected continuation point.");
        } while (!point.IsEmpty);
        if (count != total) throw new InvalidOperationException("Raw history did not return the entire requested range.");
    }

    /// <summary>保持官方请求通道的真实历史服务路径，节点级错误由调用方按场景核对。</summary>
    private async ValueTask<HistoryReadResult> ReadHistoryPageAsync(ExtensionObject details, ByteString point, bool release, CancellationToken cancellationToken)
    {
        var response = (HistoryReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new HistoryReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Both,
            HistoryReadDetails = details,
            ReleaseContinuationPoints = release,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode, ContinuationPoint = point } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("HistoryRead returned an incomplete node result.");
        return response.Results[0];
    }

    /// <summary>实际消费或释放续点后验证拒绝重用，并完整执行一次新的历史查询验证会话仍可使用。</summary>
    private async ValueTask HistoryContinuationAsync(CancellationToken cancellationToken)
    {
        var details = new ExtensionObject(new ReadRawModifiedDetails
        {
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize + 1),
            NumValuesPerNode = (uint)_batchSize
        });
        var first = await ReadHistoryPageAsync(details, ByteString.Empty, false, cancellationToken);
        RequireContinuationValues(first, 0, _batchSize);
        var point = first.ContinuationPoint;
        if (point.IsEmpty) throw new InvalidOperationException("HistoryRead omitted a required continuation point.");
        var last = await ReadHistoryPageAsync(details, point, _workload == "HistoryRelease", cancellationToken);
        Good(last.StatusCode);
        if (!last.ContinuationPoint.IsEmpty) throw new InvalidOperationException("HistoryRead retained a released or exhausted continuation point.");
        if (_workload == "HistoryReuse") RequireContinuationValues(last, _batchSize, 1);
        var stale = await ReadHistoryPageAsync(details, point, false, cancellationToken);
        if (stale.StatusCode.Code != StatusCodes.BadContinuationPointInvalid.Code || !stale.ContinuationPoint.IsEmpty)
            throw new InvalidOperationException("HistoryRead accepted a stale continuation point.");
        var recovered = await ReadHistoryPageAsync(details, ByteString.Empty, false, cancellationToken);
        RequireContinuationValues(recovered, 0, _batchSize);
        if (recovered.ContinuationPoint.IsEmpty) throw new InvalidOperationException("HistoryRead failed after rejecting a stale continuation point.");
        var completed = await ReadHistoryPageAsync(details, recovered.ContinuationPoint, false, cancellationToken);
        RequireContinuationValues(completed, _batchSize, 1);
        if (!completed.ContinuationPoint.IsEmpty) throw new InvalidOperationException("HistoryRead did not complete its recovery query.");
    }

    /// <summary>游标生命周期内逐值核对页面内容，拒绝重复页、缺项和错序。</summary>
    private static void RequireContinuationValues(HistoryReadResult result, int start, int length)
    {
        Good(result.StatusCode);
        if (!result.HistoryData.TryGetValue<HistoryData>(out var data) || data.DataValues.Count != length)
            throw new InvalidOperationException("History continuation returned an incorrect page length.");
        for (var index = 0; index < data.DataValues.Count; index++)
        {
            var value = data.DataValues[index];
            if (value.StatusCode.Code != StatusCodes.Good.Code || value.SourceTimestamp != HistoryContract.Origin.AddSeconds(start + index)
                || value.ServerTimestamp != HistoryContract.Origin || value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
                || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar || value.WrappedValue.GetDouble() != HistoryContract.Value(start + index))
                throw new InvalidOperationException("History continuation returned an incorrect value, time or quality.");
        }
    }

    /// <summary>通过官方HistoryUpdate提交同一六字段事件向量，所有插入状态必须成功。</summary>
    private async ValueTask PrepareEventHistoryAsync(ushort ns, CancellationToken cancellationToken)
    {
        _historyNode = new NodeId(HistoryContract.EventNodeName, ns);
        _eventIds = new byte[HistoryContract.SampleCount][];
        _eventMessages = new string[_eventIds.Length];
        var rows = new HistoryEventFieldList[_eventIds.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            _eventIds[index] = HistoryContract.EventId(index);
            _eventMessages[index] = HistoryContract.EventMessage(index);
            rows[index] = new HistoryEventFieldList
            {
                EventFields = new[]
            {
                Variant.From(ByteString.From(_eventIds[index])), Variant.From(ObjectTypeIds.BaseEventType), Variant.From(_historyNode),
                Variant.From((DateTimeUtc)HistoryContract.Origin.AddSeconds(index)), Variant.From(new LocalizedText(_eventMessages[index])),
                Variant.From(HistoryContract.EventSeverity(index))
            }
            };
        }
        var result = await SendHistoryUpdateAsync(new UpdateEventDetails
        {
            NodeId = _historyNode,
            Filter = CreateEventFilter(),
            PerformInsertReplace = PerformUpdateType.Insert,
            EventData = rows
        }, cancellationToken);
        if (result.StatusCode.Code != StatusCodes.Good.Code || result.OperationResults.Count != rows.Length)
            throw new InvalidOperationException("Event history did not commit the complete source vector.");
        foreach (var status in result.OperationResults)
            if (status.Code != StatusCodes.GoodEntryInserted.Code) throw new InvalidOperationException("Event history rejected a source event.");
    }

    /// <summary>官方实时订阅及归档读取共用完整六字段投影，保留真实选择项。</summary>
    private static EventFilter CreateEventFilter() => new()
    {
        SelectClauses = new[]
        { EventField("EventId"), EventField("EventType"), EventField("SourceNode"),
            EventField("Time"), EventField("Message"), EventField("Severity") }
    };

    /// <summary>使用官方标准常量解析BaseEventType字段，保留实际声明类型与属性身份。</summary>
    private static SimpleAttributeOperand EventField(string name) => new()
    {
        TypeDefinitionId = ObjectTypeIds.BaseEventType,
        AttributeId = Attributes.Value,
        BrowsePath = new[] { new QualifiedName(name) }
    };

    /// <summary>完整遍历事件及过滤结果；允许官方先分页后过滤产生空页，但必须有进度并最终精确收齐。</summary>
    private async ValueTask ReadEventHistoryAsync(CancellationToken cancellationToken)
    {
        var reverse = _workload is "HistoryEventsReverse" or "HistoryEventsPagedReverse" or "HistoryEventsFilteredReverse" or "HistoryEventsFilteredPagedReverse";
        var paged = _workload is "HistoryEventsPaged" or "HistoryEventsPagedReverse" or "HistoryEventsFilteredPaged" or "HistoryEventsFilteredPagedReverse"
            or "HistoryEventsConsumePaged";
        var filtered = _workload is "HistoryEventsFiltered" or "HistoryEventsFilteredPaged" or "HistoryEventsFilteredReverse" or "HistoryEventsFilteredPagedReverse";
        var filter = CreateEventFilter();
        if (filtered)
            filter.WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement
                { FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
                    { new ExtensionObject(EventField("Severity")), new ExtensionObject(new LiteralOperand { Value = Variant.From(HistoryContract.EventSeverityThreshold) }) } } }
            };
        var details = new ExtensionObject(new ReadEventDetails
        {
            Filter = filter,
            StartTime = HistoryContract.Origin.AddSeconds(reverse ? _batchSize - 1 : 0),
            EndTime = HistoryContract.Origin.AddSeconds(reverse ? -1 : _batchSize),
            NumValuesPerNode = paged ? HistoryContract.PageSize : (uint)_batchSize
        });
        var total = filtered ? (_batchSize + 1) / 2 : _batchSize;
        var point = ByteString.Empty;
        var count = 0;
        var pages = 0;
        do
        {
            var response = (HistoryReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new HistoryReadRequest
            {
                RequestHeader = Header(),
                TimestampsToReturn = TimestampsToReturn.Neither,
                HistoryReadDetails = details,
                NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode, ContinuationPoint = point } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results.Count != 1) throw new InvalidOperationException("Event history returned an incomplete node result.");
            var result = response.Results[0];
            if (!result.HistoryData.TryGetValue<HistoryEvent>(out var data) || count + data.Events.Count > total
                || result.StatusCode.Code != StatusCodes.Good.Code
                    && (result.StatusCode.Code != StatusCodes.GoodNoData.Code || data.Events.Count != 0))
                throw new InvalidOperationException("Event history returned an invalid page.");
            foreach (var item in data.Events)
            {
                var index = filtered ? (reverse ? (_batchSize - 1) / 2 * 2 - count * 2 : count * 2) : reverse ? _batchSize - count - 1 : count;
                var fields = item.EventFields;
                if (fields.Count != 6 || fields[0].TypeInfo.BuiltInType != BuiltInType.ByteString || fields[0].TypeInfo.ValueRank != ValueRanks.Scalar
                    || !fields[0].GetByteString().Span.SequenceEqual(_eventIds[index])
                    || fields[1].TypeInfo.BuiltInType != BuiltInType.NodeId || fields[1].TypeInfo.ValueRank != ValueRanks.Scalar
                    || fields[1].GetNodeId() != ObjectTypeIds.BaseEventType
                    || fields[2].TypeInfo.BuiltInType != BuiltInType.NodeId || fields[2].TypeInfo.ValueRank != ValueRanks.Scalar || fields[2].GetNodeId() != _historyNode
                    || fields[3].TypeInfo.BuiltInType != BuiltInType.DateTime || fields[3].TypeInfo.ValueRank != ValueRanks.Scalar
                    || fields[3].GetDateTime() != HistoryContract.Origin.AddSeconds(index)
                    || fields[4].TypeInfo.BuiltInType != BuiltInType.LocalizedText || fields[4].TypeInfo.ValueRank != ValueRanks.Scalar
                    || fields[4].GetLocalizedText().Text != _eventMessages[index] || fields[4].GetLocalizedText().Locale is not null
                    || fields[5].TypeInfo.BuiltInType != BuiltInType.UInt16 || fields[5].TypeInfo.ValueRank != ValueRanks.Scalar
                    || fields[5].GetUInt16() != HistoryContract.EventSeverity(index))
                    throw new InvalidOperationException("Event history changed its identity, order or projected field values.");
                count++;
            }
            point = result.ContinuationPoint;
            await InjectFaultAsync(cancellationToken);
            if (++pages > HistoryContract.SampleCount + 1) throw new InvalidOperationException("Event history did not finish within the source page bound.");
        } while (!point.IsEmpty);
        if (count != total) throw new InvalidOperationException("Event history did not return every expected matching event.");
    }

    /// <summary>用官方客户端核对同一会话和缺失订阅的逐项拒绝，并验证原会话仍能改变发布模式。</summary>
    private async ValueTask VerifyTransferOwnershipAsync(int iteration, CancellationToken cancellationToken)
    {
        var channel = _discovery!.TransportChannel;
        var response = (TransferSubscriptionsResponse)await channel.SendRequestAsync(new TransferSubscriptionsRequest
        { RequestHeader = Header(), SubscriptionIds = new[] { _subscription, uint.MaxValue }, SendInitialValues = true }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        var results = response.Results;
        if (results.Count != 2 || results[0].StatusCode != StatusCodes.BadNothingToDo
            || results[1].StatusCode != StatusCodes.BadSubscriptionIdInvalid
            || results[0].AvailableSequenceNumbers.Count != 0 || results[1].AvailableSequenceNumbers.Count != 0)
            throw new InvalidOperationException("Transfer returned an incorrect status, order or retransmission sequence.");
        var mode = (SetPublishingModeResponse)await channel.SendRequestAsync(new SetPublishingModeRequest
        { RequestHeader = Header(), SubscriptionIds = new[] { _subscription }, PublishingEnabled = (iteration & 1) == 0 }, cancellationToken);
        Good(mode.ResponseHeader.ServiceResult);
        RequireStatuses(mode.Results, 1);
    }

    /// <summary>读取完整官方发现响应，核对应用、端点和匿名策略的实际业务字段。</summary>
    private async ValueTask DiscoverAsync(CancellationToken cancellationToken)
    {
        if (_workload == "FindServers")
        {
            var response = (FindServersResponse)await _discovery!.TransportChannel.SendRequestAsync(
                new FindServersRequest { RequestHeader = Header() }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            var found = false;
            foreach (var server in response.Servers)
            {
                if (string.IsNullOrEmpty(server.ApplicationUri) || server.ApplicationName.Text == null)
                    throw new InvalidOperationException("FindServers returned an incomplete description.");
                if (server.ApplicationUri == TransportContract.ServerUri && server.DiscoveryUrls.Count > 0) found = true;
            }
            if (!found) throw new InvalidOperationException("FindServers omitted the running application.");
        }
        else
        {
            var response = (GetEndpointsResponse)await _discovery!.TransportChannel.SendRequestAsync(
                new GetEndpointsRequest { RequestHeader = Header() }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            var found = false;
            foreach (var endpoint in response.Endpoints)
            {
                if (endpoint.Server.ApplicationUri != TransportContract.ServerUri || string.IsNullOrEmpty(endpoint.EndpointUrl))
                    throw new InvalidOperationException("GetEndpoints returned an incorrect application.");
                if (endpoint.SecurityMode != _mode || endpoint.SecurityPolicyUri != _settings.PolicyUri) continue;
                foreach (var token in endpoint.UserIdentityTokens)
                    if (token.TokenType == UserTokenType.Anonymous && !string.IsNullOrEmpty(token.PolicyId)) found = true;
            }
            if (!found) throw new InvalidOperationException("GetEndpoints omitted the declared anonymous policy.");
        }
    }

    /// <summary>关闭原物理通道后在新通道激活原令牌，原订阅和原变量必须继续可用。</summary>
    private async ValueTask RecoverDisconnectedSessionAsync(CancellationToken cancellationToken)
    {
        await _discovery!.TransportChannel.CloseAsync(cancellationToken);
        _discovery.Dispose();
        _discovery = null;
        await ReopenSessionChannelAsync(cancellationToken);
        var mode = (SetPublishingModeResponse)await _discovery!.TransportChannel.SendRequestAsync(new SetPublishingModeRequest
        { RequestHeader = Header(), SubscriptionIds = new[] { _subscription }, PublishingEnabled = false }, cancellationToken);
        Good(mode.ResponseHeader.ServiceResult);
        RequireStatuses(mode.Results, 1);
        await ReadValuesAsync(0, 0, cancellationToken);
    }

    /// <summary>原官方物理通道关闭后由独立会话产生积压，新通道重新激活原令牌和原订阅。</summary>
    private async ValueTask RecoverNotificationsAsync(int iteration, CancellationToken cancellationToken)
    {
        var token = _token;
        var original = _recoveryMessage ?? throw new InvalidOperationException("The unacknowledged recovery notification is missing.");
        await _discovery!.TransportChannel.CloseAsync(cancellationToken);
        _discovery.Dispose();
        _discovery = null;
        await WriteRecoveryBatchAsync(iteration * 2 + 1, cancellationToken);
        await WriteRecoveryBatchAsync(iteration * 2 + 2, cancellationToken);
        await ReopenSessionChannelAsync(cancellationToken);
        if (_token != token) throw new InvalidOperationException("Recovery replaced the original session token.");
        var replay = (RepublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new RepublishRequest
        { RequestHeader = Header(), SubscriptionId = _subscription, RetransmitSequenceNumber = original.SequenceNumber }, cancellationToken);
        Good(replay.ResponseHeader.ServiceResult);
        if (!original.IsEqual(replay.NotificationMessage)) throw new InvalidOperationException("Recovery changed the original notification.");
        await ConsumeRecoveryBacklogAsync(iteration * 2 + 1, original.SequenceNumber, cancellationToken);
        await ReadValuesAsync(iteration * 2 + 2, 0, cancellationToken);
    }

    /// <summary>独立官方会话写入后等待原监控项真实采样，两个离线批次仍全部进入原队列。</summary>
    private async ValueTask WriteRecoveryBatchAsync(int valueIteration, CancellationToken cancellationToken)
    {
        var writes = new WriteValue[_batchSize];
        for (var index = 0; index < writes.Length; index++)
            writes[index] = new WriteValue
            {
                NodeId = _nodes[index],
                AttributeId = Attributes.Value,
                Value = new DataValue(Variant.From(VariableValue(valueIteration, index)))
            };
        var writer = _recoveryWriter!;
        var response = (WriteResponse)await writer._discovery!.TransportChannel.SendRequestAsync(new WriteRequest
        { RequestHeader = writer.Header(), NodesToWrite = writes }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, writes.Length);
        var barrier = (CallResponse)await writer._discovery.TransportChannel.SendRequestAsync(new CallRequest
        {
            RequestHeader = writer.Header(),
            MethodsToCall = new[] { new CallMethodRequest
            {
                ObjectId = _calculator, MethodId = new NodeId(RecoverySampling.MethodName, _calculator.NamespaceIndex),
                InputArguments = new[] { Variant.From(valueIteration), Variant.From(_batchSize) }
            } }
        }, cancellationToken);
        Good(barrier.ResponseHeader.ServiceResult);
        if (barrier.Results.Count != 1 || barrier.Results[0].StatusCode.Code != StatusCodes.Good.Code
            || barrier.Results[0].OutputArguments.Count != 1 || barrier.Results[0].OutputArguments[0].GetInt32() != _batchSize)
            throw new InvalidOperationException("The recovery sampling barrier did not confirm the complete batch.");
        // 与候选端保持相同采样边界，保留两批离线输入而不依赖请求耗时。
        await Task.Delay(MonitorContract.SampleDelay(TransportContract.PublishingInterval), cancellationToken);
    }

    /// <summary>按句柄验证两批离线值及连续通知序号，重传全部正文并检查已确认消息退出目录。</summary>
    private async ValueTask ConsumeRecoveryBacklogAsync(int firstValue, uint previous, CancellationToken cancellationToken)
    {
        var counts = new int[_batchSize];
        var received = 0;
        var acknowledged = _sequence;
        for (var attempt = 0; received < _batchSize * 2 && attempt < TransportContract.MaximumPublishResponses; attempt++)
        {
            var response = (PublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new PublishRequest
            {
                RequestHeader = Header(),
                SubscriptionAcknowledgements = _sequence == 0 ? ArrayOf<SubscriptionAcknowledgement>.Empty : new[]
                    { new SubscriptionAcknowledgement { SubscriptionId = _subscription, SequenceNumber = _sequence } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _sequence == 0 ? 0 : 1);
            if (response.SubscriptionId != _subscription || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("Recovery Publish changed notification ownership or time.");
            foreach (var available in response.AvailableSequenceNumbers)
                if (available == acknowledged) throw new InvalidOperationException("An acknowledged notification remains retransmittable.");
            acknowledged = 0;
            _sequence = 0;
            var message = response.NotificationMessage;
            if (message.NotificationData.Count == 0) continue;
            var expected = previous == uint.MaxValue ? 1 : previous + 1;
            if (message.SequenceNumber != expected) throw new InvalidOperationException("Recovery lost or duplicated a notification sequence.");
            foreach (var extension in message.NotificationData)
            {
                if (!extension.TryGetValue<DataChangeNotification>(out var notification))
                    throw new InvalidOperationException("Recovery returned an unexpected notification type.");
                foreach (var item in notification.MonitoredItems)
                {
                    var index = checked((int)item.ClientHandle - 1);
                    if ((uint)index >= (uint)counts.Length || counts[index] >= 2)
                        throw new InvalidOperationException("Recovery returned an unknown or duplicate notification handle.");
                    Good(item.Value.StatusCode);
                    if (item.Value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
                        || item.Value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                        || item.Value.WrappedValue.GetDouble() != VariableValue(firstValue + counts[index], index)
                        || item.Value.SourceTimestamp != default || item.Value.ServerTimestamp != default)
                        throw new InvalidOperationException($"Recovery changed an offline value, order or timestamps: first={firstValue}, index={index}, count={counts[index]}, expected={VariableValue(firstValue + counts[index], index):R}, actual={item.Value.WrappedValue}, type={item.Value.WrappedValue.TypeInfo}, source={item.Value.SourceTimestamp:O}, server={item.Value.ServerTimestamp:O}.");
                    counts[index]++;
                    received++;
                }
            }
            var replay = (RepublishResponse)await _discovery.TransportChannel.SendRequestAsync(new RepublishRequest
            { RequestHeader = Header(), SubscriptionId = _subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
            Good(replay.ResponseHeader.ServiceResult);
            if (!message.IsEqual(replay.NotificationMessage)) throw new InvalidOperationException("Republish changed an offline notification.");
            previous = _sequence = message.SequenceNumber;
            acknowledged = _sequence;
            _recoveryMessage = message;
        }
        if (received != _batchSize * 2) throw new InvalidOperationException("Recovery did not deliver the complete offline backlog.");
    }

    /// <summary>独立新通道经过官方握手和端点服务后真实关闭，所有请求都不借用原业务会话。</summary>
    private async ValueTask ChannelLifecycleAsync(CancellationToken cancellationToken)
    {
        using var channel = await OpenBenchmarkChannelAsync(cancellationToken);
        var endpoints = await channel.GetEndpointsAsync(default, cancellationToken);
        var found = false;
        foreach (var endpoint in endpoints)
            if (endpoint.SecurityPolicyUri == _settings.PolicyUri && endpoint.SecurityMode == _mode
                && endpoint.Server.ApplicationUri == TransportContract.ServerUri) found = true;
        if (!found) throw new InvalidOperationException("The new channel did not reach the declared server endpoint.");
        await channel.TransportChannel.CloseAsync(cancellationToken);
    }

    /// <summary>使用官方通道完整创建、激活、读取和关闭另一会话，原会话随后必须保持可用。</summary>
    private async ValueTask SessionLifecycleAsync(CancellationToken cancellationToken, TaskCompletionSource? faultReady = null)
    {
        var channel = _discovery!.TransportChannel;
        var nonce = RandomNumberGenerator.GetBytes(TransportContract.SessionNonceLength);
        var created = (CreateSessionResponse)await channel.SendRequestAsync(new CreateSessionRequest
        {
            RequestHeader = Header(NodeId.Null),
            EndpointUrl = _discovery.Endpoint.EndpointUrl,
            SessionName = TransportContract.ClientUri,
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = TransportContract.ClientUri,
                ProductUri = TransportContract.ModelUri,
                ApplicationName = new LocalizedText(TransportContract.ClientUri),
                ApplicationType = ApplicationType.Client
            },
            ClientNonce = ByteString.Create(nonce),
            ClientCertificate = _security == null ? default : ByteString.Create(_security.LocalCertificate.RawData),
            // 两端请求相同期限，避免握手尚未完成就使临时会话过期。
            RequestedSessionTimeout = _workload == "SessionExpiration" ? TransportContract.ExpiringSessionTimeout : TransportContract.SessionTimeout,
            MaxResponseMessageSize = TransportContract.MaximumMessageBytes
        }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        if (created.SessionId.IsNull || created.AuthenticationToken.IsNull || created.AuthenticationToken == _token
            || !double.IsFinite(created.RevisedSessionTimeout) || created.RevisedSessionTimeout <= 0)
            throw new InvalidOperationException("CreateSession returned invalid session metadata.");
        var token = created.AuthenticationToken;
        var expired = false;
        Exception? failure = null;
        try
        {
            UserTokenPolicy? selectedPolicy = null;
            foreach (var endpoint in created.ServerEndpoints)
            {
                if (endpoint.SecurityMode != _mode || endpoint.SecurityPolicyUri != _settings.PolicyUri) continue;
                foreach (var policy in endpoint.UserIdentityTokens)
                    if (policy.TokenType == Enum.Parse<UserTokenType>(_settings.Identity)) selectedPolicy = policy;
            }
            if (selectedPolicy == null || string.IsNullOrEmpty(selectedPolicy.PolicyId))
                throw new InvalidOperationException("CreateSession omitted the requested user policy.");
            var firstSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData();
            var user = _security == null ? (new ExtensionObject(new AnonymousIdentityToken { PolicyId = selectedPolicy.PolicyId }), new SignatureData())
                : await _security.CreateUserTokenAsync(selectedPolicy, created.ServerNonce, _application!.ApplicationConfiguration!, channel.MessageContext, cancellationToken);
            var activation = await channel.SendRequestAsync(new ActivateSessionRequest
            {
                ClientSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData(),
                RequestHeader = Header(token),
                UserIdentityToken = user.Item1,
                UserTokenSignature = user.Item2
            }, cancellationToken);
            Good(activation.ResponseHeader.ServiceResult);
            var activated = (ActivateSessionResponse)activation;
            if (_faultPending)
            {
                /// <summary>原通道被替换后重新激活当前临时令牌，挑战始终取最近一次服务器响应。</summary>
                async ValueTask RecoverOwnedSessionAsync(CancellationToken cancellation)
                {
                    channel = _discovery!.TransportChannel;
                    created.ServerNonce = activated.ServerNonce;
                    var identity = _security == null
                        ? (new ExtensionObject(new AnonymousIdentityToken { PolicyId = selectedPolicy.PolicyId }), new SignatureData())
                        : await _security.CreateUserTokenAsync(selectedPolicy, created.ServerNonce,
                            _application!.ApplicationConfiguration!, channel.MessageContext, cancellation);
                    activated = (ActivateSessionResponse)await channel.SendRequestAsync(new ActivateSessionRequest
                    {
                        RequestHeader = Header(token),
                        ClientSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData(),
                        UserIdentityToken = identity.Item1,
                        UserTokenSignature = identity.Item2
                    }, cancellation);
                    Good(activated.ResponseHeader.ServiceResult);
                }
                await InjectFaultAsync(cancellationToken, RecoverOwnedSessionAsync);
            }
            faultReady?.TrySetResult();
            await RequireSessionValueAsync(token, cancellationToken);
            if (_workload is "SessionShared4" or "SessionShared16" or "HostingLifecycle")
                await VerifySessionIsolationAsync(token, cancellationToken);
            if (_workload == "SessionExpiration")
            {
                // 等待实际修订期限及一次维护周期，不能通过主动关闭冒充到期。
                await Task.Delay(TimeSpan.FromMilliseconds(created.RevisedSessionTimeout + 1100), cancellationToken);
                try
                {
                    var response = await channel.SendRequestAsync(new ReadRequest { RequestHeader = Header(token), NodesToRead = new[] { new ReadValueId { NodeId = _nodes[0], AttributeId = Attributes.Value } } }, cancellationToken);
                    Good(response.ResponseHeader.ServiceResult);
                    throw new InvalidOperationException("The expired session still accepted a service request.");
                }
                catch (ServiceResultException exception) when (exception.StatusCode.Code == StatusCodes.BadSessionIdInvalid.Code
                    || exception.StatusCode.Code == StatusCodes.BadSessionClosed.Code)
                { expired = true; }
            }
            if (_workload is "SessionReactivation" or "AuthenticationGeneration")
            {
                var previous = created.ServerNonce;
                created.ServerNonce = activated.ServerNonce;
                if (_security != null && (created.ServerNonce.Length < TransportContract.SessionNonceLength
                    || created.ServerNonce.Memory.Span.SequenceEqual(previous.Memory.Span)))
                    throw new InvalidOperationException("ActivateSession did not rotate its authentication challenge.");
                var nextUser = _security == null
                    ? (new ExtensionObject(new AnonymousIdentityToken { PolicyId = selectedPolicy.PolicyId }), new SignatureData())
                    : await _security.CreateUserTokenAsync(selectedPolicy, created.ServerNonce,
                        _application!.ApplicationConfiguration!, channel.MessageContext, cancellationToken);
                var reactivated = await channel.SendRequestAsync(new ActivateSessionRequest
                {
                    RequestHeader = Header(token),
                    ClientSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData(),
                    UserIdentityToken = nextUser.Item1,
                    UserTokenSignature = nextUser.Item2
                }, cancellationToken);
                Good(reactivated.ResponseHeader.ServiceResult);
                if (_workload == "AuthenticationGeneration")
                {
                    if (_security == null) throw new InvalidOperationException("Authentication generation requires a protected identity.");
                    var rejected = false;
                    try
                    {
                        var response = await channel.SendRequestAsync(new ActivateSessionRequest { RequestHeader = Header(token), ClientSignature = firstSignature, UserIdentityToken = user.Item1, UserTokenSignature = user.Item2 }, cancellationToken);
                        Good(response.ResponseHeader.ServiceResult);
                    }
                    catch (ServiceResultException exception) when (exception.StatusCode.Code == StatusCodes.BadApplicationSignatureInvalid.Code
                        || exception.StatusCode.Code == StatusCodes.BadIdentityTokenRejected.Code
                        || exception.StatusCode.Code == StatusCodes.BadUserSignatureInvalid.Code
                        || exception.StatusCode.Code == StatusCodes.BadNonceInvalid.Code)
                    { rejected = true; }
                    if (!rejected) throw new InvalidOperationException("A stale authentication generation was accepted.");
                }
                await RequireSessionValueAsync(token, cancellationToken);
            }
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            if (!expired)
            {
                using var cleanup = new CancellationTokenSource(TransportContract.OperationTimeout);
                try
                {
                    var closed = await channel.SendRequestAsync(new CloseSessionRequest
                    { RequestHeader = Header(token), DeleteSubscriptions = true }, cleanup.Token);
                    Good(closed.ResponseHeader.ServiceResult);
                }
                // 两端同样保留业务失败，清理错误不能替换原始证据。
                catch when (failure != null) { }
            }
        }
        await RequireSessionValueAsync(_token, cancellationToken);
    }

    /// <summary>同一官方通道上的订阅、续点和文件句柄只能由创建它们的会话消费。</summary>
    private async ValueTask VerifySessionIsolationAsync(NodeId owner, CancellationToken cancellationToken)
    {
        var channel = _discovery!.TransportChannel;
        var created = (CreateSubscriptionResponse)await channel.SendRequestAsync(new CreateSubscriptionRequest
        {
            RequestHeader = Header(owner),
            RequestedPublishingInterval = TransportContract.PublishingInterval,
            RequestedLifetimeCount = TransportContract.SessionIsolationLifetime,
            RequestedMaxKeepAliveCount = TransportContract.SubscriptionKeepAlive,
            PublishingEnabled = false
        }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        var id = created.SubscriptionId;
        if (id == 0) throw new InvalidOperationException("The shared session subscription is missing.");
        ByteString point = default;
        uint handle = 0;
        Exception? failure = null;
        try
        {
            var foreign = (SetPublishingModeResponse)await channel.SendRequestAsync(new SetPublishingModeRequest
            { RequestHeader = Header(), SubscriptionIds = new[] { id } }, cancellationToken);
            Good(foreign.ResponseHeader.ServiceResult);
            if (foreign.Results.Count != 1 || foreign.Results[0] != StatusCodes.BadSubscriptionIdInvalid)
                throw new InvalidOperationException("A shared session accessed another session's subscription.");
            var browse = (BrowseResponse)await channel.SendRequestAsync(new BrowseRequest
            {
                RequestHeader = Header(owner),
                RequestedMaxReferencesPerNode = 1,
                NodesToBrowse = new[] { new BrowseDescription { NodeId = _values, BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.Organizes, ResultMask = (uint)BrowseResultMask.All } }
            }, cancellationToken);
            Good(browse.ResponseHeader.ServiceResult);
            if (browse.Results.Count != 1) throw new InvalidOperationException("The shared session browse response is incomplete.");
            Good(browse.Results[0].StatusCode);
            point = browse.Results[0].ContinuationPoint;
            if (point.IsEmpty) throw new InvalidOperationException("The shared session continuation point is missing.");
            var next = (BrowseNextResponse)await channel.SendRequestAsync(new BrowseNextRequest
            { RequestHeader = Header(), ContinuationPoints = new[] { point } }, cancellationToken);
            Good(next.ResponseHeader.ServiceResult);
            if (next.Results.Count != 1 || next.Results[0].StatusCode != StatusCodes.BadContinuationPointInvalid)
                throw new InvalidOperationException("A shared session accessed another session's continuation point.");
            var opened = (CallResponse)await channel.SendRequestAsync(new CallRequest
            {
                RequestHeader = Header(owner),
                MethodsToCall = new[] { new CallMethodRequest
                { ObjectId = _file, MethodId = MethodIds.FileType_Open, InputArguments = new[] { Variant.From((byte)1) } } }
            }, cancellationToken);
            Good(opened.ResponseHeader.ServiceResult);
            if (opened.Results.Count != 1) throw new InvalidOperationException("The shared session file open result is incomplete.");
            Good(opened.Results[0].StatusCode);
            if (opened.Results[0].OutputArguments.Count != 1)
                throw new InvalidOperationException("The shared session file handle is missing.");
            handle = opened.Results[0].OutputArguments[0].GetUInt32();
            var access = (CallResponse)await channel.SendRequestAsync(new CallRequest
            {
                RequestHeader = Header(),
                MethodsToCall = new[] { new CallMethodRequest
                { ObjectId = _file, MethodId = MethodIds.FileType_GetPosition, InputArguments = new[] { Variant.From(handle) } } }
            }, cancellationToken);
            Good(access.ResponseHeader.ServiceResult);
            if (access.Results.Count != 1 || (access.Results[0].StatusCode != StatusCodes.BadUserAccessDenied && access.Results[0].StatusCode != StatusCodes.BadInvalidArgument && access.Results[0].StatusCode != StatusCodes.BadInvalidState))
                throw new InvalidOperationException("A shared session accessed another session's file handle.");
            var own = (CallResponse)await channel.SendRequestAsync(new CallRequest
            {
                RequestHeader = Header(owner),
                MethodsToCall = new[] { new CallMethodRequest
                { ObjectId = _file, MethodId = MethodIds.FileType_GetPosition, InputArguments = new[] { Variant.From(handle) } } }
            }, cancellationToken);
            Good(own.ResponseHeader.ServiceResult);
            if (own.Results.Count != 1) throw new InvalidOperationException("The shared session file position result is incomplete.");
            Good(own.Results[0].StatusCode);
            if (own.Results[0].OutputArguments.Count != 1 || own.Results[0].OutputArguments[0].GetUInt64() != 0)
                throw new InvalidOperationException("Foreign access changed the owning session's file cursor.");
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TransportContract.OperationTimeout);
                try
                {
                    if (handle != 0)
                    {
                        var closed = (CallResponse)await channel.SendRequestAsync(new CallRequest
                        {
                            RequestHeader = Header(owner),
                            MethodsToCall = new[] { new CallMethodRequest
                            { ObjectId = _file, MethodId = MethodIds.FileType_Close, InputArguments = new[] { Variant.From(handle) } } }
                        }, cleanup.Token);
                        Good(closed.ResponseHeader.ServiceResult);
                        if (closed.Results.Count != 1) throw new InvalidOperationException("The shared session file close result is incomplete.");
                        Good(closed.Results[0].StatusCode);
                    }
                }
                finally
                {
                    try
                    {
                        if (!point.IsEmpty)
                        {
                            var released = (BrowseNextResponse)await channel.SendRequestAsync(new BrowseNextRequest
                            { RequestHeader = Header(owner), ReleaseContinuationPoints = true, ContinuationPoints = new[] { point } }, cleanup.Token);
                            Good(released.ResponseHeader.ServiceResult);
                            if (released.Results.Count != 1) throw new InvalidOperationException("The shared session continuation release result is incomplete.");
                            Good(released.Results[0].StatusCode);
                        }
                    }
                    finally
                    {
                        var deleted = (DeleteSubscriptionsResponse)await channel.SendRequestAsync(new DeleteSubscriptionsRequest
                        { RequestHeader = Header(owner), SubscriptionIds = new[] { id } }, cleanup.Token);
                        Good(deleted.ResponseHeader.ServiceResult);
                        RequireStatuses(deleted.Results, 1);
                    }
                }
            }
            // 清理仍全部执行，次生错误记录到日志但不能覆盖首个业务异常。
            catch (Exception cleanupError) when (failure != null) { Console.Error.WriteLine(cleanupError); }
        }
    }

    /// <summary>按明确会话令牌读取真实变量，核对值、品质与关闭后的会话隔离。</summary>
    private async ValueTask RequireSessionValueAsync(NodeId token, CancellationToken cancellationToken)
    {
        var response = (ReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(token),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = _nodes[0], AttributeId = Attributes.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1 || response.Results[0].StatusCode.Code != StatusCodes.Good.Code
            || response.Results[0].WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
            || response.Results[0].WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
            || response.Results[0].WrappedValue.GetDouble() != VariableValue(0, 0)
            || response.Results[0].SourceTimestamp != default || response.Results[0].ServerTimestamp != default)
            throw new InvalidOperationException("Session lifecycle read returned an incorrect value or metadata.");
    }

    /// <summary>使用官方服务创建订阅，逐项核对修订后的生命周期和发布时间。</summary>
    private async ValueTask<uint> CreateSubscriptionAsync(bool publishing, CancellationToken cancellationToken)
    {
        var response = (CreateSubscriptionResponse)await _discovery!.TransportChannel.SendRequestAsync(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = TransportContract.PublishingInterval,
            RequestedLifetimeCount = TransportContract.SubscriptionLifetime,
            RequestedMaxKeepAliveCount = TransportContract.SubscriptionKeepAlive,
            PublishingEnabled = publishing,
            MaxNotificationsPerPublish = (uint)_batchSize
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.SubscriptionId == 0 || !double.IsFinite(response.RevisedPublishingInterval) || response.RevisedPublishingInterval <= 0
            || response.RevisedMaxKeepAliveCount == 0 || response.RevisedLifetimeCount < (ulong)response.RevisedMaxKeepAliveCount * 3)
            throw new InvalidOperationException("CreateSubscription returned invalid revised parameters.");
        return response.SubscriptionId;
    }

    /// <summary>每次计量均真实创建、修改、切换发布状态并删除订阅，不能复用上一操作的生命周期。</summary>
    private async ValueTask SubscriptionLifecycleAsync(CancellationToken cancellationToken)
    {
        var id = await CreateSubscriptionAsync(false, cancellationToken);
        await InjectFaultAsync(cancellationToken);
        var channel = _discovery!.TransportChannel;
        try
        {
            var modified = (ModifySubscriptionResponse)await channel.SendRequestAsync(new ModifySubscriptionRequest
            {
                RequestHeader = Header(),
                SubscriptionId = id,
                RequestedPublishingInterval = TransportContract.PublishingInterval * 2,
                RequestedLifetimeCount = TransportContract.SubscriptionLifetime,
                RequestedMaxKeepAliveCount = TransportContract.SubscriptionKeepAlive,
                MaxNotificationsPerPublish = 1
            }, cancellationToken);
            Good(modified.ResponseHeader.ServiceResult);
            if (!double.IsFinite(modified.RevisedPublishingInterval) || modified.RevisedPublishingInterval <= 0
                || modified.RevisedMaxKeepAliveCount == 0 || modified.RevisedLifetimeCount < (ulong)modified.RevisedMaxKeepAliveCount * 3)
                throw new InvalidOperationException("ModifySubscription returned invalid revised parameters.");
            foreach (var enabled in new[] { true, false })
            {
                var mode = (SetPublishingModeResponse)await channel.SendRequestAsync(new SetPublishingModeRequest
                { RequestHeader = Header(), SubscriptionIds = new[] { id }, PublishingEnabled = enabled }, cancellationToken);
                Good(mode.ResponseHeader.ServiceResult);
                RequireStatuses(mode.Results, 1);
            }
        }
        finally
        {
            var deleted = (DeleteSubscriptionsResponse)await channel.SendRequestAsync(new DeleteSubscriptionsRequest
            { RequestHeader = Header(), SubscriptionIds = new[] { id } }, cancellationToken);
            Good(deleted.ResponseHeader.ServiceResult);
            RequireStatuses(deleted.Results, 1);
        }
    }

    /// <summary>官方监控项使用相同节点、业务句柄和队列预算，验证身份唯一性及实际修订。</summary>
    private async ValueTask<uint[]> CreateMonitoredItemsAsync(MonitoringMode mode, CancellationToken cancellationToken)
    {
        var items = new MonitoredItemCreateRequest[_batchSize];
        for (var index = 0; index < items.Length; index++)
            items[index] = new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                { NodeId = _nodes[index], AttributeId = Attributes.Value },
                MonitoringMode = mode,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = (uint)index + 1,
                    SamplingInterval = _workload == "RecoveryNotifications" ? TransportContract.PublishingInterval : 0,
                    QueueSize = _workload == "RecoveryNotifications" ? 4u : 1u,
                    DiscardOldest = true
                }
            };
        var response = (CreateMonitoredItemsResponse)await _discovery!.TransportChannel.SendRequestAsync(new CreateMonitoredItemsRequest
        { RequestHeader = Header(), SubscriptionId = _subscription, TimestampsToReturn = TimestampsToReturn.Neither, ItemsToCreate = items }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != _batchSize) throw new InvalidOperationException("CreateMonitoredItems returned an incomplete batch.");
        var ids = new uint[_batchSize];
        var unique = new HashSet<uint>();
        for (var index = 0; index < ids.Length; index++)
        {
            var result = response.Results[index];
            Good(result.StatusCode);
            if (result.MonitoredItemId == 0 || !double.IsFinite(result.RevisedSamplingInterval)
                || result.RevisedSamplingInterval < 0 || result.RevisedQueueSize == 0)
                throw new InvalidOperationException("CreateMonitoredItems returned invalid revised parameters.");
            if (_workload == "RecoveryNotifications" && (result.RevisedSamplingInterval != TransportContract.PublishingInterval || result.RevisedQueueSize < 4))
                throw new InvalidOperationException("Recovery requires the declared sampling interval and the complete offline queue.");
            ids[index] = result.MonitoredItemId;
            if (!unique.Add(ids[index])) throw new InvalidOperationException("CreateMonitoredItems reused an active identity.");
        }
        return ids;
    }

    /// <summary>完整批量生命周期包括修改、模式切换、触发链接和最终删除，所有操作进入计量。</summary>
    private async ValueTask MonitoredItemLifecycleAsync(CancellationToken cancellationToken)
    {
        var ids = await CreateMonitoredItemsAsync(MonitoringMode.Disabled, cancellationToken);
        await InjectFaultAsync(cancellationToken);
        var channel = _discovery!.TransportChannel;
        try
        {
            var items = new MonitoredItemModifyRequest[ids.Length];
            for (var index = 0; index < ids.Length; index++)
                items[index] = new MonitoredItemModifyRequest
                {
                    MonitoredItemId = ids[index],
                    RequestedParameters = new MonitoringParameters
                    { ClientHandle = (uint)index + 1, SamplingInterval = TransportContract.PublishingInterval, QueueSize = 2, DiscardOldest = true }
                };
            var modified = (ModifyMonitoredItemsResponse)await channel.SendRequestAsync(new ModifyMonitoredItemsRequest
            { RequestHeader = Header(), SubscriptionId = _subscription, TimestampsToReturn = TimestampsToReturn.Neither, ItemsToModify = items }, cancellationToken);
            Good(modified.ResponseHeader.ServiceResult);
            if (modified.Results.Count != ids.Length) throw new InvalidOperationException("ModifyMonitoredItems returned an incomplete batch.");
            foreach (var result in modified.Results)
            {
                Good(result.StatusCode);
                if (result.RevisedQueueSize == 0 || result.RevisedSamplingInterval < 0 || !double.IsFinite(result.RevisedSamplingInterval))
                    throw new InvalidOperationException("ModifyMonitoredItems returned invalid revised parameters.");
            }
            foreach (var mode in new[] { MonitoringMode.Sampling, MonitoringMode.Disabled })
            {
                var changed = (SetMonitoringModeResponse)await channel.SendRequestAsync(new SetMonitoringModeRequest
                { RequestHeader = Header(), SubscriptionId = _subscription, MonitoredItemIds = ids, MonitoringMode = mode }, cancellationToken);
                Good(changed.ResponseHeader.ServiceResult);
                RequireStatuses(changed.Results, ids.Length);
            }
            if (ids.Length > 1)
            {
                var links = ids.AsSpan(1).ToArray();
                var added = (SetTriggeringResponse)await channel.SendRequestAsync(new SetTriggeringRequest
                { RequestHeader = Header(), SubscriptionId = _subscription, TriggeringItemId = ids[0], LinksToAdd = links }, cancellationToken);
                Good(added.ResponseHeader.ServiceResult);
                RequireStatuses(added.AddResults, links.Length);
                var removed = (SetTriggeringResponse)await channel.SendRequestAsync(new SetTriggeringRequest
                { RequestHeader = Header(), SubscriptionId = _subscription, TriggeringItemId = ids[0], LinksToRemove = links }, cancellationToken);
                Good(removed.ResponseHeader.ServiceResult);
                RequireStatuses(removed.RemoveResults, links.Length);
            }
        }
        finally
        {
            var deleted = (DeleteMonitoredItemsResponse)await channel.SendRequestAsync(new DeleteMonitoredItemsRequest
            { RequestHeader = Header(), SubscriptionId = _subscription, MonitoredItemIds = ids }, cancellationToken);
            Good(deleted.ResponseHeader.ServiceResult);
            RequireStatuses(deleted.Results, ids.Length);
        }
    }

    /// <summary>独立消费每个句柄与实际值，按需真实重传并比较完整通知，不以收到任意消息作为完成。</summary>
    private async ValueTask ConsumeChangesAsync(int iteration, CancellationToken cancellationToken)
    {
        var seen = new bool[_batchSize];
        var count = 0;
        for (var attempt = 0; count < seen.Length && attempt < TransportContract.MaximumPublishResponses; attempt++)
        {
            var response = (PublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new PublishRequest
            {
                RequestHeader = Header(),
                SubscriptionAcknowledgements = _sequence == 0 ? ArrayOf<SubscriptionAcknowledgement>.Empty : new[]
                    { new SubscriptionAcknowledgement { SubscriptionId = _subscription, SequenceNumber = _sequence } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _sequence == 0 ? 0 : 1);
            if (response.SubscriptionId != _subscription || response.NotificationMessage.SequenceNumber == 0 || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("Publish returned incorrect notification metadata.");
            _sequence = 0;
            var message = response.NotificationMessage;
            if (message.NotificationData.Count == 0) continue;
            foreach (var extension in message.NotificationData)
            {
                if (!extension.TryGetValue<DataChangeNotification>(out var notification))
                    throw new InvalidOperationException("Publish returned an unexpected notification type.");
                foreach (var item in notification.MonitoredItems)
                {
                    var index = checked((int)item.ClientHandle - 1);
                    if ((uint)index >= (uint)seen.Length || seen[index]) throw new InvalidOperationException("Publish returned an unknown or duplicate handle.");
                    Good(item.Value.StatusCode);
                    if (item.Value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double || item.Value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                        || item.Value.WrappedValue.GetDouble() != VariableValue(iteration, index)
                        || item.Value.SourceTimestamp != default || item.Value.ServerTimestamp != default)
                        throw new InvalidOperationException($"Publish did not preserve the complete changed value: workload={_workload}, item={index}, expected={VariableValue(iteration, index)}, actual={item.Value.WrappedValue}, source={item.Value.SourceTimestamp:O}, server={item.Value.ServerTimestamp:O}.");
                    seen[index] = true;
                    count++;
                }
            }
            if (_workload == "DataChangeRepublish")
            {
                var replay = (RepublishResponse)await _discovery.TransportChannel.SendRequestAsync(new RepublishRequest
                { RequestHeader = Header(), SubscriptionId = _subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
                Good(replay.ResponseHeader.ServiceResult);
                if (!message.IsEqual(replay.NotificationMessage)) throw new InvalidOperationException("Republish changed the original notification.");
            }
            if (_workload == "RecoveryNotifications" || PersistenceContract.IsWorkload(_workload)) _recoveryMessage = message;
            _sequence = message.SequenceNumber;
        }
        if (count != seen.Length) throw new InvalidOperationException("Publish did not deliver the complete changed batch.");
    }

    /// <summary>通过官方原生监控项服务配置同一个事件队列和服务端过滤条件。</summary>
    private async ValueTask CreateEventMonitorAsync(CancellationToken cancellationToken)
    {
        var filter = CreateEventFilter();
        if (_workload == "EventsFiltered")
            filter.WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement
                { FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
                    { new ExtensionObject(EventField("Severity")),
                        new ExtensionObject(new LiteralOperand { Value = Variant.From(TransportContract.EventThreshold) }) } } }
            };
        var response = (CreateMonitoredItemsResponse)await _discovery!.TransportChannel.SendRequestAsync(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = _eventSource, AttributeId = Attributes.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = TransportContract.EventClientHandle, QueueSize = TransportContract.NotificationQueueCapacity,
                    DiscardOldest = true, Filter = new ExtensionObject(filter)
                }
            } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1 || response.Results[0].StatusCode.Code != StatusCodes.Good.Code
            || response.Results[0].MonitoredItemId == 0 || response.Results[0].RevisedQueueSize < _batchSize)
            throw new InvalidOperationException("The event monitor did not preserve the requested queue capacity.");
    }

    /// <summary>每批事件都由真实远端Call产生，官方通道完整编码请求并核对结果。</summary>
    private async ValueTask ReportEventsAsync(int iteration, CancellationToken cancellationToken)
    {
        var filtered = _workload == "EventsFiltered";
        var response = (CallResponse)await _discovery!.TransportChannel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(),
            MethodsToCall = new[] { new CallMethodRequest
            {
                ObjectId = _eventSource, MethodId = _raiseEvents,
                InputArguments = new[] { Variant.From(iteration), Variant.From(_batchSize), Variant.From(filtered) }
            } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1 || response.Results[0].StatusCode.Code != StatusCodes.Good.Code
            || response.Results[0].OutputArguments.Count != 1
            || response.Results[0].OutputArguments[0].TypeInfo.BuiltInType != BuiltInType.Int32
            || response.Results[0].OutputArguments[0].TypeInfo.ValueRank != ValueRanks.Scalar
            || response.Results[0].OutputArguments[0].GetInt32() != (filtered ? _batchSize * 2 : _batchSize))
            throw new InvalidOperationException("The event method did not generate the complete batch.");
    }

    /// <summary>官方解码器逐条消费事件，真实筛选、顺序和字段均与对应批次核对。</summary>
    private async ValueTask ConsumeEventsAsync(int iteration, CancellationToken cancellationToken)
    {
        var count = 0;
        for (var attempt = 0; count < _batchSize && attempt < TransportContract.MaximumPublishResponses; attempt++)
        {
            var response = (PublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new PublishRequest
            {
                RequestHeader = Header(),
                SubscriptionAcknowledgements = _sequence == 0 ? ArrayOf<SubscriptionAcknowledgement>.Empty : new[]
                    { new SubscriptionAcknowledgement { SubscriptionId = _subscription, SequenceNumber = _sequence } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _sequence == 0 ? 0 : 1);
            var message = response.NotificationMessage;
            if (response.SubscriptionId != _subscription || message.SequenceNumber == 0 || message.PublishTime == default)
                throw new InvalidOperationException("Publish returned incorrect event metadata.");
            _sequence = 0;
            if (message.NotificationData.Count == 0) continue;
            foreach (var extension in message.NotificationData)
            {
                if (!extension.TryGetValue<EventNotificationList>(out var notification))
                    throw new InvalidOperationException("Publish returned an unexpected event notification.");
                foreach (var value in notification.Events)
                {
                    var index = _workload == "EventsFiltered" ? count * 2 : count;
                    var fields = value.EventFields;
                    if (count >= _batchSize || value.ClientHandle != TransportContract.EventClientHandle || fields.Count != 6
                        || fields[0].TypeInfo.BuiltInType != BuiltInType.ByteString || fields[0].TypeInfo.ValueRank != ValueRanks.Scalar
                        || !TransportContract.MatchesEventId(fields[0].GetByteString().Span, iteration, index)
                        || fields[1].TypeInfo.BuiltInType != BuiltInType.NodeId || fields[1].TypeInfo.ValueRank != ValueRanks.Scalar
                        || fields[1].GetNodeId() != ObjectTypeIds.BaseEventType
                        || fields[2].TypeInfo.BuiltInType != BuiltInType.NodeId || fields[2].TypeInfo.ValueRank != ValueRanks.Scalar
                        || fields[2].GetNodeId() != _eventSource
                        || fields[3].TypeInfo.BuiltInType != BuiltInType.DateTime || fields[3].TypeInfo.ValueRank != ValueRanks.Scalar
                        || fields[3].GetDateTime().ToDateTime() != TransportContract.EventTime(iteration, index)
                        || fields[4].TypeInfo.BuiltInType != BuiltInType.LocalizedText || fields[4].TypeInfo.ValueRank != ValueRanks.Scalar
                        || fields[4].GetLocalizedText().Text != _eventMessages[index] || fields[4].GetLocalizedText().Locale != null
                        || fields[5].TypeInfo.BuiltInType != BuiltInType.UInt16 || fields[5].TypeInfo.ValueRank != ValueRanks.Scalar
                        || fields[5].GetUInt16() != TransportContract.EventHighSeverity)
                        throw new InvalidOperationException("Publish changed event identity, order, filtering or fields.");
                    count++;
                }
            }
            if (_workload == "EventsRepublish")
            {
                var replay = (RepublishResponse)await _discovery.TransportChannel.SendRequestAsync(new RepublishRequest
                { RequestHeader = Header(), SubscriptionId = _subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
                Good(replay.ResponseHeader.ServiceResult);
                if (!message.IsEqual(replay.NotificationMessage)) throw new InvalidOperationException("Republish changed the original notification.");
            }
            _sequence = message.SequenceNumber;
        }
        if (count != _batchSize) throw new InvalidOperationException("Publish did not deliver the complete event batch.");
    }

    /// <summary>所有逐项状态的数量与精确 Good 一并核对，不能只接受服务头成功。</summary>
    private static void RequireStatuses(ArrayOf<StatusCode> statuses, int count)
    {
        if (statuses.Count != count) throw new InvalidOperationException("A service returned an incomplete status array.");
        foreach (var status in statuses) Good(status);
    }

    /// <summary>独立构造官方节点属性，通过四种管理服务及后继读取验证完整动态节点生命周期。</summary>
    private async ValueTask NodeLifecycleAsync(int iteration, CancellationToken cancellationToken)
    {
        var channel = _discovery!.TransportChannel;
        var nodes = new AddNodesItem[_batchSize];
        for (var index = 0; index < nodes.Length; index++)
            nodes[index] = new AddNodesItem
            {
                ParentNodeId = _calculator,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                RequestedNewNodeId = _managedNodes[index],
                BrowseName = new QualifiedName(_names[index], _calculator.NamespaceIndex),
                NodeClass = NodeClass.Variable,
                TypeDefinition = VariableTypeIds.BaseDataVariableType,
                NodeAttributes = new ExtensionObject(new VariableAttributes
                {
                    SpecifiedAttributes = (uint)(NodeAttributesMask.DisplayName | NodeAttributesMask.Value | NodeAttributesMask.DataType
                        | NodeAttributesMask.ValueRank | NodeAttributesMask.AccessLevel | NodeAttributesMask.UserAccessLevel),
                    DisplayName = new LocalizedText(_names[index]),
                    DataType = DataTypeIds.Double,
                    ValueRank = ValueRanks.Scalar,
                    Value = Variant.From(VariableValue(iteration, index)),
                    AccessLevel = AccessLevels.CurrentReadOrWrite,
                    UserAccessLevel = AccessLevels.CurrentReadOrWrite
                })
            };
        var created = (AddNodesResponse)await channel.SendRequestAsync(new AddNodesRequest { RequestHeader = Header(), NodesToAdd = nodes }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        if (created.Results.Count != nodes.Length) throw new InvalidOperationException("AddNodes returned an incomplete batch.");
        for (var index = 0; index < nodes.Length; index++)
        {
            Good(created.Results[index].StatusCode);
            if (created.Results[index].AddedNodeId != _managedNodes[index]) throw new InvalidOperationException("AddNodes changed a requested identity.");
        }
        var additions = new AddReferencesItem[_batchSize];
        var removals = new DeleteReferencesItem[_batchSize];
        var deletes = new DeleteNodesItem[_batchSize];
        var reads = new ReadValueId[_batchSize];
        for (var index = 0; index < nodes.Length; index++)
        {
            additions[index] = new AddReferencesItem
            {
                SourceNodeId = _values,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IsForward = true,
                TargetNodeId = _managedNodes[index],
                TargetNodeClass = NodeClass.Variable
            };
            removals[index] = new DeleteReferencesItem
            {
                SourceNodeId = _values,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                IsForward = true,
                TargetNodeId = _managedNodes[index],
                DeleteBidirectional = true
            };
            deletes[index] = new DeleteNodesItem { NodeId = _managedNodes[index], DeleteTargetReferences = true };
            reads[index] = new ReadValueId { NodeId = _managedNodes[index], AttributeId = Attributes.Value };
        }
        var values = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        { RequestHeader = Header(), NodesToRead = reads, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken);
        Good(values.ResponseHeader.ServiceResult);
        if (values.Results.Count != _batchSize) throw new InvalidOperationException("Managed read returned an incomplete batch.");
        for (var index = 0; index < _batchSize; index++)
        {
            Good(values.Results[index].StatusCode);
            if (values.Results[index].WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double
                || values.Results[index].WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                || values.Results[index].WrappedValue.GetDouble() != VariableValue(iteration, index))
                throw new InvalidOperationException("AddNodes did not preserve the declared Double value.");
        }
        var added = (AddReferencesResponse)await channel.SendRequestAsync(new AddReferencesRequest
        { RequestHeader = Header(), ReferencesToAdd = additions }, cancellationToken);
        Good(added.ResponseHeader.ServiceResult);
        RequireStatuses(added.Results, additions.Length);
        await RequireManagedReferencesAsync(true, cancellationToken);
        var removed = (DeleteReferencesResponse)await channel.SendRequestAsync(new DeleteReferencesRequest
        { RequestHeader = Header(), ReferencesToDelete = removals }, cancellationToken);
        Good(removed.ResponseHeader.ServiceResult);
        RequireStatuses(removed.Results, removals.Length);
        await RequireManagedReferencesAsync(false, cancellationToken);
        var deleted = (DeleteNodesResponse)await channel.SendRequestAsync(new DeleteNodesRequest
        { RequestHeader = Header(), NodesToDelete = deletes }, cancellationToken);
        Good(deleted.ResponseHeader.ServiceResult);
        RequireStatuses(deleted.Results, deletes.Length);
        var missing = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        { RequestHeader = Header(), NodesToRead = reads, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken);
        Good(missing.ResponseHeader.ServiceResult);
        if (missing.Results.Count != _batchSize) throw new InvalidOperationException("Deleted-node read returned an incomplete batch.");
        foreach (var item in missing.Results)
            if (item.StatusCode.Code != StatusCodes.BadNodeIdUnknown.Code) throw new InvalidOperationException("DeleteNodes retained a created node.");
    }

    /// <summary>通过真实浏览核对引用副作用，管理服务只返回 Good 不能证明图已经改变。</summary>
    private async ValueTask RequireManagedReferencesAsync(bool expected, CancellationToken cancellationToken)
    {
        var descriptions = new BrowseDescription[_batchSize];
        for (var index = 0; index < descriptions.Length; index++)
            descriptions[index] = new BrowseDescription
            {
                NodeId = _managedNodes[index],
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                BrowseDirection = BrowseDirection.Inverse,
                ResultMask = (uint)BrowseResultMask.All
            };
        var response = (BrowseResponse)await _discovery!.TransportChannel.SendRequestAsync(new BrowseRequest
        { RequestHeader = Header(), NodesToBrowse = descriptions }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != descriptions.Length) throw new InvalidOperationException("Managed browse returned an incomplete batch.");
        foreach (var result in response.Results)
        {
            Good(result.StatusCode);
            if (!result.ContinuationPoint.IsEmpty || result.References.Count != (expected ? 1 : 0))
                throw new InvalidOperationException("Managed reference mutation did not preserve the expected graph.");
            if (expected)
            {
                var reference = result.References[0];
                if (reference.NodeId != new ExpandedNodeId(_values) || reference.IsForward || reference.ReferenceTypeId != ReferenceTypeIds.Organizes
                    || reference.NodeClass != NodeClass.Object || reference.BrowseName != new QualifiedName(TransportContract.ValuesName, _values.NamespaceIndex)
                    || reference.DisplayName.Text != TransportContract.ValuesName || !string.IsNullOrEmpty(reference.DisplayName.Locale)
                    || reference.TypeDefinition != new ExpandedNodeId(ObjectTypeIds.FolderType))
                    throw new InvalidOperationException("Managed reference mutation changed the target or reference metadata.");
            }
        }
    }

    /// <summary>原生浏览返回全部一千条引用，校验唯一身份、全部投影字段和完整终页。</summary>
    private async ValueTask BrowseAsync(CancellationToken cancellationToken)
    {
        var response = (BrowseResponse)await _discovery!.TransportChannel.SendRequestAsync(new BrowseRequest
        {
            RequestHeader = Header(),
            RequestedMaxReferencesPerNode = _workload == "BrowsePaged"
                ? TransportContract.BrowsePageSize : TransportContract.VariableCount,
            NodesToBrowse = new[] { new BrowseDescription { NodeId = _values, BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.Organizes, IncludeSubtypes = false, NodeClassMask = (uint)NodeClass.Variable,
                ResultMask = (uint)BrowseResultMask.All } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("Browse returned an incomplete result.");
        var result = response.Results[0];
        var seen = new bool[TransportContract.VariableCount];
        var count = 0;
        var pages = 0;
        while (true)
        {
            Good(result.StatusCode);
            if (result.References.Count == 0 || ++pages > TransportContract.VariableCount
                || _workload == "BrowsePaged" && result.References.Count > TransportContract.BrowsePageSize)
                throw new InvalidOperationException("Browse returned an empty or oversized page.");
            foreach (var reference in result.References)
            {
                if (!reference.NodeId.TryGetValue(out string name) || !name.StartsWith("Value.", StringComparison.Ordinal)
                    || !int.TryParse(name.AsSpan("Value.".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || (uint)index >= TransportContract.VariableCount || seen[index]
                    || reference.NodeId != new ExpandedNodeId(_nodes[index]) || name != _names[index]
                    || reference.ReferenceTypeId != ReferenceTypeIds.Organizes || !reference.IsForward || reference.NodeClass != NodeClass.Variable
                    || reference.BrowseName != new QualifiedName(_names[index], _values.NamespaceIndex)
                    || reference.DisplayName.Text != _names[index] || !string.IsNullOrEmpty(reference.DisplayName.Locale)
                    || reference.TypeDefinition != new ExpandedNodeId(VariableTypeIds.BaseDataVariableType))
                    throw new InvalidOperationException("Browse returned an incorrect or duplicated reference.");
                seen[index] = true;
                count++;
            }
            if (result.ContinuationPoint.IsEmpty) break;
            if (_workload != "BrowsePaged" || count >= TransportContract.VariableCount)
                throw new InvalidOperationException("Browse retained an unexpected continuation point.");
            var next = (BrowseNextResponse)await _discovery.TransportChannel.SendRequestAsync(new BrowseNextRequest
            {
                RequestHeader = Header(),
                ContinuationPoints = new[] { result.ContinuationPoint }
            }, cancellationToken);
            Good(next.ResponseHeader.ServiceResult);
            if (next.Results.Count != 1) throw new InvalidOperationException("BrowseNext returned an incomplete result.");
            result = next.Results[0];
        }
        if (count != TransportContract.VariableCount)
            throw new InvalidOperationException("Browse did not return the entire declared graph.");
    }

    /// <summary>官方原生路径翻译采用相同批量和起点，核对每项最终节点及完整路径消费。</summary>
    private async ValueTask TranslateAsync(CancellationToken cancellationToken)
    {
        var paths = new BrowsePath[_batchSize];
        for (var index = 0; index < paths.Length; index++)
            paths[index] = new BrowsePath
            {
                StartingNode = _values,
                RelativePath = new RelativePath
                {
                    Elements = new[] { new RelativePathElement
                {
                    ReferenceTypeId = ReferenceTypeIds.Organizes, TargetName = new QualifiedName(_names[index], _values.NamespaceIndex)
                } }
                }
            };
        var response = (TranslateBrowsePathsToNodeIdsResponse)await _discovery!.TransportChannel.SendRequestAsync(
            new TranslateBrowsePathsToNodeIdsRequest { RequestHeader = Header(), BrowsePaths = paths }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != _batchSize) throw new InvalidOperationException("Translate returned an incomplete batch.");
        for (var index = 0; index < response.Results.Count; index++)
        {
            var result = response.Results[index];
            Good(result.StatusCode);
            if (result.Targets.Count != 1 || result.Targets[0].TargetId != new ExpandedNodeId(_nodes[index])
                || result.Targets[0].RemainingPathIndex != uint.MaxValue)
                throw new InvalidOperationException("Translate did not preserve the complete target path.");
        }
    }

    /// <summary>通过官方通道提交查询或发现服务请求，核对标准拒绝及同一会话的后续读取结果。</summary>
    private async ValueTask VerifyServiceRefusalAsync(CancellationToken cancellationToken)
    {
        IServiceRequest request;
        if (_workload == "QueryFirst")
            request = new QueryFirstRequest
            {
                RequestHeader = Header(),
                MaxDataSetsToReturn = 1,
                MaxReferencesToReturn = 1,
                NodeTypes = new[] { new NodeTypeDescription
                {
                    TypeDefinitionNode = ObjectTypeIds.BaseObjectType, IncludeSubTypes = true,
                    DataToReturn = new[] { new QueryDataDescription { AttributeId = Attributes.NodeId, RelativePath = new RelativePath() } }
                } }
            };
        else if (TransportContract.IsQueryWorkload(_workload))
            request = new QueryNextRequest
            {
                RequestHeader = Header(),
                ReleaseContinuationPoint = _workload == "QueryNextRelease",
                ContinuationPoint = ByteString.Create("unknown-query-cursor"u8)
            };
        else if (_workload == "FindServersOnNetworkRefused")
            request = new FindServersOnNetworkRequest
            { RequestHeader = Header(), StartingRecordId = 0, MaxRecordsToReturn = 1, ServerCapabilityFilter = new[] { "DA" } };
        else
        {
            var server = new RegisteredServer
            {
                ServerUri = TransportContract.ServerUri,
                ProductUri = TransportContract.ModelUri,
                ServerNames = new[] { new LocalizedText("Benchmark server") },
                ServerType = ApplicationType.Server,
                DiscoveryUrls = new[] { "opc.tcp://localhost:4840/registered" },
                IsOnline = true
            };
            request = _workload == "RegisterServerRefused"
                ? new RegisterServerRequest { RequestHeader = Header(), Server = server }
                : new RegisterServer2Request { RequestHeader = Header(), Server = server, DiscoveryConfiguration = Array.Empty<ExtensionObject>() };
        }
        StatusCode status;
        try
        {
            status = (await _discovery!.TransportChannel.SendRequestAsync(request, cancellationToken)).ResponseHeader.ServiceResult;
        }
        catch (ServiceResultException error)
        {
            status = error.StatusCode;
        }
        if (status != StatusCodes.BadServiceUnsupported)
            throw new InvalidOperationException($"Expected BadServiceUnsupported from {_workload}, received {status}.");
        await ReadValuesAsync(0, 0, cancellationToken);
    }

    /// <summary>按返回的注册身份完成真实读取并注销，包含三个服务和全部结果消费。</summary>
    private async ValueTask RegisterReadAsync(CancellationToken cancellationToken)
    {
        var channel = _discovery!.TransportChannel;
        var registered = (RegisterNodesResponse)await channel.SendRequestAsync(new RegisterNodesRequest
        {
            RequestHeader = Header(),
            NodesToRegister = _nodes.AsSpan(0, _batchSize).ToArray()
        }, cancellationToken);
        Good(registered.ResponseHeader.ServiceResult);
        if (registered.RegisteredNodeIds.Count != _batchSize) throw new InvalidOperationException("RegisterNodes returned an incomplete batch.");
        try
        {
            var reads = new ReadValueId[_batchSize];
            for (var index = 0; index < reads.Length; index++)
                reads[index] = new ReadValueId { NodeId = registered.RegisteredNodeIds[index], AttributeId = Attributes.Value };
            var response = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
            {
                RequestHeader = Header(),
                NodesToRead = reads,
                TimestampsToReturn = TimestampsToReturn.Neither
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results.Count != _batchSize) throw new InvalidOperationException("Registered read returned an incomplete batch.");
            for (var index = 0; index < response.Results.Count; index++)
            {
                var value = response.Results[index];
                Good(value.StatusCode);
                if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                    || value.WrappedValue.GetDouble() != VariableValue(0, index) || value.SourceTimestamp != default || value.ServerTimestamp != default)
                    throw new InvalidOperationException("Registered read returned an incorrect value.");
            }
        }
        finally
        {
            var response = await channel.SendRequestAsync(new UnregisterNodesRequest
            {
                RequestHeader = Header(),
                NodesToUnregister = registered.RegisteredNodeIds
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
        }
    }

    /// <summary>变化输入通过真实Int32方法参数发送，输出必须是独立Int64标量并保持准确和值。</summary>
    private async ValueTask CallAsync(int iteration, CancellationToken cancellationToken)
    {
        var response = (CallResponse)await _discovery!.TransportChannel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(),
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = _calculator, MethodId = _add,
                InputArguments = new[] { Variant.From(int.MaxValue), Variant.From(iteration) } } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("Call returned an incomplete result.");
        var result = response.Results[0];
        Good(result.StatusCode);
        foreach (var status in result.InputArgumentResults) Good(status);
        if (result.OutputArguments.Count != 1 || result.OutputArguments[0].TypeInfo.BuiltInType != BuiltInType.Int64
            || result.OutputArguments[0].TypeInfo.ValueRank != ValueRanks.Scalar || result.OutputArguments[0].GetInt64() != (long)int.MaxValue + iteration)
            throw new InvalidOperationException("Call did not preserve the complete Int64 result.");
    }

    /// <summary>请求认证、UTC时标和单调句柄进入真实官方编码路径，超时提示与新客户端一致。</summary>
    private RequestHeader Header(NodeId? token = null) => new()
    {
        AuthenticationToken = token ?? _token,
        Timestamp = DateTimeUtc.Now,
        RequestHandle = unchecked((uint)Interlocked.Increment(ref _handle)),
        TimeoutHint = _workload == "TokenOverlap" ? 120000u : (uint)TransportContract.OperationTimeout
    };

    /// <summary>仅接受精确Good，不把其它品质或子状态当作本合同的成功响应。</summary>
    private static void Good(StatusCode status)
    {
        if (status.Code != StatusCodes.Good.Code) throw new ServiceResultException(status, "A transport benchmark operation did not return Good.");
    }

    /// <summary>先真实关闭会话再释放官方通道，任何关闭失败均保留到进程退出。</summary>
    public async ValueTask DisposeAsync()
    {
        try { if (_faultControl != null) await _faultControl.DisposeAsync(); }
        finally
        {
            try
            {
                if (_discovery != null && !_token.IsNull)
                {
                    using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var response = await _discovery.TransportChannel.SendRequestAsync(new CloseSessionRequest
                    {
                        RequestHeader = Header(),
                        DeleteSubscriptions = true
                    }, shutdown.Token);
                    Good(response.ResponseHeader.ServiceResult);
                }
            }
            finally
            {
                try { _discovery?.Dispose(); }
                finally
                {
                    _discovery = null;
                    try { if (_recoveryWriter != null) await _recoveryWriter.DisposeAsync(); }
                    finally
                    {
                        try { if (_reverseManager != null) await _reverseManager.DisposeAsync(); }
                        finally
                        {
                            try { if (_application != null) await _application.DisposeAsync(); }
                            finally { _security?.Dispose(); }
                        }
                    }
                }
            }
        }
    }
}
