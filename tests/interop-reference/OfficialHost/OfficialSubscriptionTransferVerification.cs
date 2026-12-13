using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TOpcUa.InteropReference;

/// <summary>官方原始Client以真实协议在新Server进行活动和保留订阅的跨Session接管，完整核对所有权及缓存。</summary>
internal sealed class OfficialSubscriptionTransferVerification
{
    /// <summary>两个目标Session必须沿用原始业务句柄，不能重建监控项掩盖资源丢失。</summary>
    private const uint ClientHandle = 37;
    /// <summary>自有服务器不会分配的负向身份，与存在的订阅混合请求。</summary>
    private const uint UnknownId = uint.MaxValue;
    /// <summary>前置真实业务已写入的值，验证结束恢复。</summary>
    private const double OriginalValue = 44.5;
    /// <summary>活动接管后的真实数据变化。</summary>
    private const double ChangedValue = 50.5;
    /// <summary>Session关闭但保留订阅期间的后继变化。</summary>
    private const double RetainedValue = 51.5;
    /// <summary>每次创建使用独立的三十二字节RSA会话挑战。</summary>
    private const int SessionNonceLength = 32;
    /// <summary>单个服务保留五秒期限，与外层场景的取消预算分别约束。</summary>
    private const uint ServiceTimeoutMilliseconds = 5000;
    /// <summary>仅借用外部已完成信任和安全策略验证的物理通道。</summary>
    private readonly ITransportChannel _channel;
    /// <summary>当前真实端点包含用户策略及服务端证书，不根据固定索引猜测。</summary>
    private readonly EndpointDescription _endpoint;
    /// <summary>所有新Session必须继续证明原客户端应用身份。</summary>
    private readonly OfficialCertificate _clientCertificate;
    /// <summary>服务器签名独立使用该已验证公共证书核对。</summary>
    private readonly OfficialCertificate _serverCertificate;
    /// <summary>创建Session时沿用已认证应用URI，不伪造另一应用。</summary>
    private readonly string _applicationUri;
    /// <summary>合法用户令牌按每个新Session的独立挑战重新编码，不重放旧凭据封装。</summary>
    private readonly Func<ByteString, CancellationToken, Task<(ExtensionObject Token, SignatureData Signature)>> _identity;
    /// <summary>总取消期限由当前官方客户端进程控制。</summary>
    private readonly CancellationToken _cancellationToken;
    /// <summary>请求头句柄由本场景独占递增。</summary>
    private uint _handle;

    /// <summary>只保存必要协议上下文，证书、通道及用户身份均由调用方拥有。</summary>
    private OfficialSubscriptionTransferVerification(ITransportChannel channel, EndpointDescription endpoint, OfficialCertificate clientCertificate,
        OfficialCertificate serverCertificate, string applicationUri,
        Func<ByteString, CancellationToken, Task<(ExtensionObject Token, SignatureData Signature)>> identity, CancellationToken cancellationToken)
    {
        _channel = channel; _endpoint = endpoint; _clientCertificate = clientCertificate; _serverCertificate = serverCertificate;
        _applicationUri = applicationUri; _identity = identity; _cancellationToken = cancellationToken;
    }

    /// <summary>原Session继续存活，目标Session和订阅仅归当前场景，完成后还原真实共享变量。</summary>
    internal static Task VerifyAsync(ITransportChannel channel, NodeId source, NodeId nodeId, EndpointDescription endpoint,
        OfficialCertificate clientCertificate, OfficialCertificate serverCertificate, string applicationUri,
        Func<ByteString, CancellationToken, Task<(ExtensionObject Token, SignatureData Signature)>> identity,
        bool authenticatedUser, CancellationToken cancellationToken)
        => new OfficialSubscriptionTransferVerification(channel, endpoint, clientCertificate, serverCertificate, applicationUri, identity,
            cancellationToken).RunAsync(source, nodeId, authenticatedUser);

    /// <summary>每次转移只调用一次服务，按源、活动目标和保留目标分别验证真实状态转换。</summary>
    private async Task RunAsync(NodeId source, NodeId nodeId, bool authenticatedUser)
    {
        await ReadAsync(source, nodeId, OriginalValue);
        var created = await SendAsync<CreateSubscriptionResponse>(source, new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 2,
            PublishingEnabled = true
        });
        var id = created.SubscriptionId;
        if (id == 0 || id == UnknownId)
            throw new InvalidOperationException("The independent transfer fixture returned an invalid subscription identity.");
        var monitored = await SendAsync<CreateMonitoredItemsResponse>(source, new CreateMonitoredItemsRequest
        {
            SubscriptionId = id,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = ClientHandle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true }
            } }
        });
        if (monitored.Results.Count != 1 || monitored.Results[0].StatusCode != StatusCodes.Good || monitored.Results[0].MonitoredItemId == 0)
            throw new InvalidOperationException("The independent transfer monitored item was not established.");
        var first = await NextDataAsync(source, id, OriginalValue);
        if (authenticatedUser)
        {
            var denied = await OpenAsync(anonymous: true);
            await TransferAsync(denied, id, true, StatusCodes.BadUserAccessDenied);
            await ReadAsync(denied, nodeId, OriginalValue);
            await ReplayAsync(source, id, first);
            await SendAsync<CloseSessionResponse>(denied, new CloseSessionRequest { DeleteSubscriptions = true });
            Console.WriteLine("SubscriptionTransferIdentityVerification: official client; distinct valid identity refused and original subscription preserved.");
        }
        var target = await OpenAsync();
        if (target == source)
            throw new InvalidOperationException("The independent transfer target reused the source session identity.");
        var transferred = await TransferAsync(target, id, true, StatusCodes.Good);
        RequireAvailable(transferred.AvailableSequenceNumbers, first.SequenceNumber);
        await ReplayAsync(target, id, first);
        await RequireReplayFailureAsync(source, id, first.SequenceNumber, StatusCodes.BadSubscriptionIdInvalid);
        var status = await SendAsync<PublishResponse>(source, new PublishRequest());
        if (status.SubscriptionId != id || status.NotificationMessage.NotificationData.Count != 1
            || !status.NotificationMessage.NotificationData[0].TryGetValue<StatusChangeNotification>(out var transferredStatus)
            || transferredStatus.Status != StatusCodes.GoodSubscriptionTransferred)
            throw new InvalidOperationException("The independent original session did not receive its subscription-transferred status.");
        await ReadAsync(source, nodeId, OriginalValue);
        var resent = await NextDataAsync(target, id, OriginalValue);
        if (resent.SequenceNumber <= first.SequenceNumber)
            throw new InvalidOperationException("The independent live transfer restarted its notification sequence.");
        await WriteAsync(target, nodeId, ChangedValue);
        var changed = await NextDataAsync(target, id, ChangedValue);
        if (changed.SequenceNumber != resent.SequenceNumber + 1)
            throw new InvalidOperationException("The independent transferred subscription did not preserve its next sequence.");
        var acknowledged = await SendAsync<PublishResponse>(target, new PublishRequest
        {
            SubscriptionAcknowledgements = new[] {
            new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = first.SequenceNumber } }
        });
        if (acknowledged.SubscriptionId != id || acknowledged.Results.Count != 1 || acknowledged.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The independent transferred subscription did not acknowledge its original message.");
        await RequireReplayFailureAsync(target, id, first.SequenceNumber, StatusCodes.BadMessageNotAvailable);
        await ReplayAsync(target, id, resent);
        await ReplayAsync(target, id, changed);
        await SendAsync<CloseSessionResponse>(target, new CloseSessionRequest { DeleteSubscriptions = false });
        await WriteAsync(source, nodeId, RetainedValue);
        var retained = await OpenAsync();
        var restored = await TransferAsync(retained, id, false, StatusCodes.Good);
        RequireAvailable(restored.AvailableSequenceNumbers, resent.SequenceNumber, changed.SequenceNumber);
        await ReplayAsync(retained, id, resent);
        await ReplayAsync(retained, id, changed);
        var future = await NextDataAsync(retained, id, RetainedValue);
        if (future.SequenceNumber != changed.SequenceNumber + 1)
            throw new InvalidOperationException("The independent retained transfer restarted or lost its notification sequence.");
        var deleted = await SendAsync<DeleteSubscriptionsResponse>(retained, new DeleteSubscriptionsRequest { SubscriptionIds = new[] { id, UnknownId } });
        if (deleted.Results.Count != 2 || deleted.Results[0] != StatusCodes.Good || deleted.Results[1] != StatusCodes.BadSubscriptionIdInvalid)
            throw new InvalidOperationException("The independent transferred subscription deletion returned incorrect per-item statuses.");
        await WriteAsync(retained, nodeId, OriginalValue);
        await ReadAsync(retained, nodeId, OriginalValue);
        await ReadAsync(source, nodeId, OriginalValue);
        await SendAsync<CloseSessionResponse>(retained, new CloseSessionRequest { DeleteSubscriptions = true });
        Console.WriteLine("SubscriptionTransferVerification: official client; live and retained transfer, ownership, replay, initial values and future changes passed.");
    }

    /// <summary>创建独立逻辑Session，BCL验证应用证明后按当前挑战生成新用户证明，不读取任何私有官方状态。</summary>
    private async Task<NodeId> OpenAsync(bool anonymous = false)
    {
        var nonce = RandomNumberGenerator.GetBytes(SessionNonceLength);
        var created = await SendAsync<CreateSessionResponse>(default, new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = _applicationUri, ApplicationType = ApplicationType.Client },
            EndpointUrl = _endpoint.EndpointUrl,
            SessionName = "OfficialSubscriptionTransfer",
            ClientNonce = ByteString.Create(nonce),
            ClientCertificate = ByteString.Create(_clientCertificate.RawData),
            RequestedSessionTimeout = 60000
        });
        var pss = _endpoint.SecurityPolicyUri == SecurityPolicies.Aes256_Sha256_RsaPss;
        var algorithm = pss ? SecurityAlgorithms.RsaPssSha256 : SecurityAlgorithms.RsaSha256;
        var padding = pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
        using var peer = _serverCertificate.AsX509Certificate2();
        using var publicKey = peer.GetRSAPublicKey()!;
        if (created.SessionId.IsNull || created.AuthenticationToken.IsNull || created.ServerNonce.Length != SessionNonceLength
            || !created.ServerCertificate.Memory.Span.SequenceEqual(_serverCertificate.RawData) || created.ServerSignature.Algorithm != algorithm
            || !publicKey.VerifyData(_clientCertificate.RawData.Concat(nonce).ToArray(), created.ServerSignature.Signature.Memory.Span,
                HashAlgorithmName.SHA256, padding))
            throw new InvalidOperationException("The independent transfer session returned an invalid identity or application signature.");
        using var local = _clientCertificate.AsX509Certificate2();
        using var privateKey = local.GetRSAPrivateKey()!;
        var signature = new SignatureData
        {
            Algorithm = algorithm,
            Signature = ByteString.Create(privateKey.SignData(
            created.ServerCertificate.Memory.ToArray().Concat(created.ServerNonce.Memory.ToArray()).ToArray(), HashAlgorithmName.SHA256, padding))
        };
        var identity = anonymous
            ? (new ExtensionObject(new AnonymousIdentityToken
            {
                PolicyId = _endpoint.UserIdentityTokens.Memory.ToArray()
                .Single(item => item.TokenType == UserTokenType.Anonymous).PolicyId
            }), new SignatureData())
            : await _identity(created.ServerNonce, _cancellationToken);
        var activated = await SendAsync<ActivateSessionResponse>(created.AuthenticationToken, new ActivateSessionRequest
        {
            ClientSignature = signature,
            UserIdentityToken = identity.Item1,
            UserTokenSignature = identity.Item2
        });
        if (activated.ServerNonce.IsEmpty || activated.ServerNonce.Memory.Span.SequenceEqual(created.ServerNonce.Memory.Span))
            throw new InvalidOperationException("The independent transfer activation did not replace its challenge.");
        return created.AuthenticationToken;
    }

    /// <summary>存在及错误ID混合请求，转移结果的数量、顺序和状态必须全部准确。</summary>
    private async Task<TransferResult> TransferAsync(NodeId token, uint id, bool initial, StatusCode expected)
    {
        var response = await SendAsync<TransferSubscriptionsResponse>(token,
            new TransferSubscriptionsRequest { SubscriptionIds = new[] { id, UnknownId }, SendInitialValues = initial });
        if (response.Results.Count != 2 || response.Results[0].StatusCode != expected
            || response.Results[1].StatusCode != StatusCodes.BadSubscriptionIdInvalid)
            throw new InvalidOperationException("The independent transfer returned incorrect per-item statuses.");
        return response.Results[0];
    }

    /// <summary>准确核对转移后的未确认目录，不遗失正文，也不复活已经确认的旧序号。</summary>
    private static void RequireAvailable(ArrayOf<uint> actual, params uint[] expected)
    {
        if (actual.Count != expected.Length)
            throw new InvalidOperationException("The independent transfer retransmission directory has an incorrect length.");
        foreach (var sequence in expected)
            if (!actual.Contains(sequence))
                throw new InvalidOperationException("The independent transfer lost an unacknowledged sequence number.");
    }

    /// <summary>有界跳过合法保活，只接受原订阅、原句柄和准确Double的真实数据通知。</summary>
    private async Task<NotificationMessage> NextDataAsync(NodeId token, uint id, double expected)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var response = await SendAsync<PublishResponse>(token, new PublishRequest());
            var message = response.NotificationMessage;
            if (response.SubscriptionId != id || message.SequenceNumber == 0 || message.PublishTime == default)
                throw new InvalidOperationException("The independent transferred subscription returned incorrect notification metadata.");
            if (message.NotificationData.Count == 0) continue;
            var item = Change(message);
            if (item.ClientHandle != ClientHandle || item.Value.StatusCode != StatusCodes.Good
                || item.Value.SourceTimestamp == default || item.Value.ServerTimestamp == default || item.Value.WrappedValue.GetDouble() != expected)
                throw new InvalidOperationException("The independent transferred notification did not preserve the expected monitored value.");
            return message;
        }
        throw new InvalidOperationException("The independent transferred subscription did not publish the expected data.");
    }

    /// <summary>只解码唯一数据变化项，未请求诊断时不接受意外正文或逐项诊断。</summary>
    private static MonitoredItemNotification Change(NotificationMessage message)
    {
        if (message.NotificationData.Count != 1 || !message.NotificationData[0].TryGetValue<DataChangeNotification>(out var change)
            || change.MonitoredItems.Count != 1 || change.DiagnosticInfos.Count != 0)
            throw new InvalidOperationException("The independent transfer notification did not contain exactly one data-change item.");
        return change.MonitoredItems[0];
    }

    /// <summary>官方独立解码后逐字段核对完整值及精确时标、序号和发布时间，不接受重新采样的同值替代。</summary>
    private async Task ReplayAsync(NodeId token, uint id, NotificationMessage expected)
    {
        var replay = await SendAsync<RepublishResponse>(token,
            new RepublishRequest { SubscriptionId = id, RetransmitSequenceNumber = expected.SequenceNumber });
        var actual = replay.NotificationMessage;
        var one = Change(actual);
        var two = Change(expected);
        if (actual.SequenceNumber != expected.SequenceNumber || actual.PublishTime != expected.PublishTime
            || one.ClientHandle != two.ClientHandle || one.Value.StatusCode != two.Value.StatusCode
            || one.Value.SourceTimestamp != two.Value.SourceTimestamp || one.Value.ServerTimestamp != two.Value.ServerTimestamp
            || one.Value.SourcePicoseconds != two.Value.SourcePicoseconds || one.Value.ServerPicoseconds != two.Value.ServerPicoseconds
            || !one.Value.WrappedValue.Equals(two.Value.WrappedValue))
            throw new InvalidOperationException("The independent subscription transfer changed a cached notification.");
    }

    /// <summary>旧所有者和已确认正文分别准确拒绝，任意其它错误都继续作为失败保留。</summary>
    private async Task RequireReplayFailureAsync(NodeId token, uint id, uint sequence, StatusCode expected)
    {
        try { await SendAsync<RepublishResponse>(token, new RepublishRequest { SubscriptionId = id, RetransmitSequenceNumber = sequence }); }
        catch (ServiceResultException error) when (error.StatusCode == expected) { return; }
        throw new InvalidOperationException("The independent server accepted an unavailable or foreign cached notification.");
    }

    /// <summary>逐项品质、准确类型和值必须同时成立，正常后继排除整体会话停止造成的假拒绝。</summary>
    private async Task ReadAsync(NodeId token, NodeId nodeId, double expected)
    {
        var response = await SendAsync<ReadResponse>(token, new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value } }
        });
        if (response.Results.Count != 1 || response.Results[0].StatusCode != StatusCodes.Good || response.Results[0].WrappedValue.GetDouble() != expected)
            throw new InvalidOperationException("The independent transfer session did not read the expected business value.");
    }

    /// <summary>写入只提交一次，准确服务及逐项状态还须由后继通知和读取验证副作用。</summary>
    private async Task WriteAsync(NodeId token, NodeId nodeId, double value)
    {
        var response = await SendAsync<WriteResponse>(token, new WriteRequest
        {
            NodesToWrite = new[] {
            new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = new DataValue(Variant.From(value)) } }
        });
        if (response.Results.Count != 1 || response.Results[0] != StatusCodes.Good)
            throw new InvalidOperationException("The independent transfer session did not commit its expected write.");
    }

    /// <summary>请求头独占并固定实际认证，官方通道直接收发标准模型，不通过新库适配或反射。</summary>
    private async Task<T> SendAsync<T>(NodeId token, IServiceRequest request) where T : class, IServiceResponse
    {
        request.RequestHeader = new RequestHeader
        {
            AuthenticationToken = token,
            RequestHandle = ++_handle,
            Timestamp = DateTimeUtc.Now,
            TimeoutHint = ServiceTimeoutMilliseconds
        };
        var response = await _channel.SendRequestAsync(request, _cancellationToken);
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good)
            throw new ServiceResultException(response.ResponseHeader.ServiceResult);
        return response as T ?? throw new InvalidOperationException("The independent transfer service returned an unexpected response type.");
    }
}
