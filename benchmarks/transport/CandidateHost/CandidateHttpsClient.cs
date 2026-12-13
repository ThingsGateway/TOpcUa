using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>HTTPS 负载通过产品会话和原生 TLS 处理器执行完整服务，不借用 TCP 通道。</summary>
internal sealed class CandidateHttpsClient : ITransportBenchmarkClient
{
    /// <summary>独立客户端拥有固定业务、节点分区及会话身份。</summary>
    private readonly string _workload;
    /// <summary>批量数量决定每次实际读写的完整节点数。</summary>
    private readonly int _batch, _clientIndex, _offset;
    /// <summary>信任叶及 HTTP 连接池存活到全部会话释放之后。</summary>
    private X509Certificate2? _trusted;
    /// <summary>同一客户端叶用于池内全部真实 TLS 握手，最后随宿主释放。</summary>
    private X509Certificate2? _tlsIdentity;
    /// <summary>真实握手验证的固定双叶，确保None/TLS的CreateSession携带实际客户端证书。</summary>
    private UaHttpsTlsBinding? _tlsBinding;
    /// <summary>池内连接只访问本轮固定端点。</summary>
    private UaHttpsConnectionPool? _http;
    /// <summary>控制会话使用独立物理池，业务池断开后仍能核验副作用并释放请求。</summary>
    private UaHttpsConnectionPool? _controlHttp;
    /// <summary>只中断业务连接池，原会话继续绑定同一产品 HTTPS 客户端。</summary>
    private RotatingHttpsConnectionPool? _connections;
    /// <summary>基础会话与独立控制会话各自拥有认证令牌。</summary>
    private UaHttpsClient? _session, _control;
    /// <summary>准备阶段发现的线上身份用于所有后续业务。</summary>
    private UaNodeId[] _nodes = Array.Empty<UaNodeId>();
    /// <summary>方法和屏障的对象身份来自远端命名空间。</summary>
    private UaNodeId _calculator, _add, _barrier;
    /// <summary>会话隔离同时核对订阅、浏览续点和真实文件句柄。</summary>
    private UaNodeId _values, _file;
    /// <summary>完整 URI 由本轮端口分配器提供。</summary>
    private Uri? _endpoint;
    /// <summary>屏障身份跨预热和测量单调递增。</summary>
    private int _sequence;

    /// <summary>固定实际 HTTPS 合同；消息安全策略不能被静默降级为 TLS/None。</summary>
    internal CandidateHttpsClient(string workload, int batch, TransportSecurity security, int clientIndex)
    {
        if (!HostingContract.IsWorkload(workload) || security.IsProtected || security.Identity != "Anonymous")
            throw new ArgumentException("The HTTPS workload requires its explicit TLS/None anonymous contract.");
        _workload = workload; _batch = batch; _clientIndex = clientIndex;
        _offset = FanoutContract.NodeOffset(workload, clientIndex, batch);
    }

    /// <summary>共享连接池中的每个会话独立激活，所有正文仍由产品 HTTPS 传输编码。</summary>
    private UaHttpsClient CreateSession(UaHttpsConnectionPool? http = null) => new(_endpoint!, http ?? _http!, new UaHttpsClientOptions
    {
        ApplicationUri = TransportContract.ClientUri,
        RequestedSessionTimeout = TransportContract.SessionTimeout,
        TlsBinding = _tlsBinding
    });

    /// <summary>完成真实 TLS、会话激活及命名空间发现后才进入预热。</summary>
    public async ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        _endpoint = new Uri(endpoint);
        _trusted = HostingContract.LoadCertificate(true, false);
        _tlsIdentity = HostingContract.LoadCertificate(false, true);
        _tlsBinding = new(_endpoint, _trusted, _tlsIdentity);
        _connections = new RotatingHttpsConnectionPool(_endpoint, () => new UaHttpsConnectionPool(_endpoint, new()
        {
            TrustedRoot = _trusted,
            ClientCertificate = _tlsIdentity,
            ServerCertificateValidation = _tlsBinding.ValidateServerCertificate,
            MaximumConnections = 16
        }));
        _http = _connections;
        _session = CreateSession();
        await _session.OpenSessionAsync(cancellationToken);
        var response = await _session.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Value is not { Type: UaBuiltInType.String, IsArray: true, Value: string[] namespaces })
            throw new InvalidOperationException("The HTTPS namespace response is incomplete.");
        var index = Array.IndexOf(namespaces, TransportContract.ModelUri);
        if (index <= 0 || index > ushort.MaxValue || Array.LastIndexOf(namespaces, TransportContract.ModelUri) != index)
            throw new InvalidOperationException("The HTTPS model namespace is missing or ambiguous.");
        var ns = checked((ushort)index);
        _nodes = new UaNodeId[_batch];
        for (var item = 0; item < _nodes.Length; item++) _nodes[item] = new UaNodeId(TransportContract.VariableName(_offset + item), ns);
        _calculator = new UaNodeId(TransportContract.CalculatorName, ns);
        _add = new UaNodeId(TransportContract.AddName, ns);
        _barrier = new UaNodeId(FanoutContract.OwnedName(ChannelBarrier.MethodName, _clientIndex), ns);
        _values = new UaNodeId(TransportContract.ValuesName, ns);
        if (_workload == "HostingLifecycle")
        {
            var files = new UaFileSystemClient(_session);
            var root = await files.FindChildAsync(UaNodeIds.FileSystem, FileSystemContract.MountName, cancellationToken);
            _file = await files.FindChildAsync(root, FileSystemContract.FileName(_clientIndex), cancellationToken);
        }
        if (_workload == "HostingRecovery")
        {
            _controlHttp = new UaHttpsConnectionPool(_endpoint, new()
            {
                TrustedRoot = _trusted,
                ClientCertificate = _tlsIdentity,
                ServerCertificateValidation = _tlsBinding.ValidateServerCertificate,
                MaximumConnections = 16
            });
            _control = CreateSession(_controlHttp);
            await _control.OpenSessionAsync(cancellationToken);
        }
    }

    /// <summary>一次业务包含完整混合请求或四个共享池会话的创建、隔离校验及关闭。</summary>
    public async ValueTask InvokeAsync(int iteration, CancellationToken cancellationToken)
    {
        if (_workload == "HostingLifecycle")
        {
            var pending = new Task[4];
            for (var index = 0; index < pending.Length; index++) pending[index] = SessionLifecycleAsync(cancellationToken).AsTask();
            await Task.WhenAll(pending);
            return;
        }
        if (_workload == "HostingRecovery") await RecoverAsync(cancellationToken);
        var writes = new WriteValue[_batch];
        for (var index = 0; index < writes.Length; index++) writes[index] = new WriteValue
        {
            NodeId = _nodes[index],
            AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(UaVariant.FromDouble(TransportContract.Value(iteration, _offset + index)))
        };
        var session = _session!;
        var written = await session.WriteAsync(new WriteRequest { NodesToWrite = writes }, cancellationToken);
        Good(written.ResponseHeader.ServiceResult);
        if (written.Results?.Length != _batch) throw new InvalidOperationException("The HTTPS write result is incomplete.");
        foreach (var status in written.Results) Good(status);
        await ReadAsync(session, iteration, cancellationToken);
        var called = await session.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = _calculator, MethodId = _add,
            InputArguments = new[] { UaVariant.FromInt32(int.MaxValue), UaVariant.FromInt32(iteration) }
        } }
        }, cancellationToken);
        Good(called.ResponseHeader.ServiceResult);
        if (called.Results is not { Length: 1 } || called.Results[0].StatusCode != UaStatusCodes.Good
            || called.Results[0].OutputArguments is not { Length: 1 } output || output[0].Type != UaBuiltInType.Int64
            || output[0].IsArray || output[0].GetInt64() != (long)int.MaxValue + iteration)
            throw new InvalidOperationException("The HTTPS call returned an incorrect result.");
        var reads = new Task[4];
        for (var index = 0; index < reads.Length; index++) reads[index] = ReadAsync(session, iteration, cancellationToken).AsTask();
        await Task.WhenAll(reads);
    }

    /// <summary>逐节点检查类型、值和时标，完整消费 HTTP 响应正文。</summary>
    private async ValueTask ReadAsync(UaHttpsClient session, int iteration, CancellationToken cancellationToken)
    {
        var reads = new ReadValueId[_batch];
        for (var index = 0; index < reads.Length; index++) reads[index] = new ReadValueId { NodeId = _nodes[index], AttributeId = UaAttributeIds.Value };
        var response = await session.ReadAsync(new ReadRequest { NodesToRead = reads, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results?.Length != _batch) throw new InvalidOperationException("The HTTPS read result is incomplete.");
        for (var index = 0; index < response.Results.Length; index++)
        {
            var value = response.Results[index];
            Good(value.StatusCode);
            if (value.Value is not { Type: UaBuiltInType.Double, IsArray: false } scalar
                || scalar.GetDouble() != TransportContract.Value(iteration, _offset + index)
                || value.SourceTimestamp != null || value.ServerTimestamp != null)
                throw new InvalidOperationException("The HTTPS read returned an incorrect value.");
        }
    }

    /// <summary>HTTPS 会话执行同样的订阅、续点和文件句柄隔离合同。</summary>
    private async ValueTask SessionLifecycleAsync(CancellationToken cancellationToken)
    {
        await using var owner = CreateSession();
        await owner.OpenSessionAsync(cancellationToken);
        if (owner.AuthenticationToken.IsNull || owner.AuthenticationToken == _session!.AuthenticationToken)
            throw new InvalidOperationException("The HTTPS session identity was reused.");
        await ReadAsync(owner, 0, cancellationToken);
        await CandidateClient.VerifySessionIsolationAsync(owner, _session, _values, _file, cancellationToken);
        await owner.CloseSessionAsync(cancellationToken);
    }

    /// <summary>三个真实在途请求取消后仍查询已提交副作用；释放屏障后同一会话继续使用。</summary>
    private async ValueTask RecoverAsync(CancellationToken cancellationToken)
    {
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var key = checked(++_sequence);
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var held = BarrierAsync(_session!, 0, key, pending.Token).AsTask();
            try
            {
                await BarrierAsync(_control!, 1, key, cancellationToken);
                if (held.IsCompleted) throw new InvalidOperationException("The HTTPS request was not held in flight.");
                var token = _session!.AuthenticationToken;
                if (cycle == 1) pending.Cancel();
                else _connections!.Interrupt();
                var cancelled = false;
                try { await held.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested
                    && error is OperationCanceledException or System.IO.IOException or ObjectDisposedException or UaException)
                { cancelled = true; }
                if (!cancelled) throw new InvalidOperationException("The HTTPS in-flight request was not cancelled.");
                await BarrierAsync(_control!, 3, key, cancellationToken);
                if (_session.AuthenticationToken != token) throw new InvalidOperationException("HTTPS recovery replaced the original session.");
            }
            finally
            {
                pending.Cancel();
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await BarrierAsync(_control!, 2, key, cleanup.Token); }
                finally
                {
                    try { await held.WaitAsync(cleanup.Token); }
                    catch (Exception error) when (error is OperationCanceledException or System.IO.IOException or ObjectDisposedException or UaException) { }
                }
            }
        }
    }

    /// <summary>控制与挂起请求都使用实际 Call 服务，检查提交及释放的完整返回值。</summary>
    private async ValueTask BarrierAsync(UaHttpsClient session, int operation, int key, CancellationToken cancellationToken)
    {
        var response = await session.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = _calculator, MethodId = _barrier,
            InputArguments = new[] { UaVariant.FromInt32(operation), UaVariant.FromInt32(key) }
        } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].OutputArguments is not { Length: 1 } output || output[0].GetInt32() != key)
            throw new InvalidOperationException("The HTTPS barrier returned an incorrect result.");
    }

    /// <summary>错误品质不计为已完成的业务。</summary>
    private static void Good(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "An HTTPS benchmark operation did not return Good.");
    }

    /// <summary>先关闭全部远端会话，再释放 HTTP 池及其借用的证书。</summary>
    public async ValueTask DisposeAsync()
    {
        try { if (_control != null) await _control.DisposeAsync(); }
        finally
        {
            try { if (_session != null) await _session.DisposeAsync(); }
            finally
            {
                try { _controlHttp?.Dispose(); }
                finally
                {
                    try { _http?.Dispose(); }
                    finally { _tlsIdentity?.Dispose(); _trusted?.Dispose(); }
                }
            }
        }
    }
}
