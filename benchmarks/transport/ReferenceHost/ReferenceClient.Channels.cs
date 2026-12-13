using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方原生通道的安全恢复与边界负载，始终保留原会话身份。</summary>
internal sealed partial class ReferenceClient
{
    /// <summary>故障只在本轮第一次资源检查点注入，后继服务消费恢复后的原资源。</summary>
    private bool _faultPending;

    /// <summary>故障控制使用独立官方连接，检查已提交副作用并释放远端挂起请求。</summary>
    private ReferenceClient? _faultControl;

    /// <summary>跨采样窗口递增屏障身份，迟到响应不会污染下一轮。</summary>
    private int _faultSequence;

    /// <summary>真实载体中断必须导致旧通道请求失败，再重新激活原认证令牌。</summary>
    private async ValueTask InjectFaultAsync(CancellationToken cancellationToken, Func<CancellationToken, ValueTask>? recoverOwnedSession = null)
    {
        if (!_faultPending) return;
        _faultPending = false;
        await PrepareFaultControlAsync(cancellationToken);
        // 初始化成功后固定本次控制会话，恢复业务通道不会替换它。
        var control = _faultControl!;
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var key = checked(++_faultSequence);
            var token = _token;
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var held = ChannelBarrierAsync(0, key, pending.Token).AsTask();
            try
            {
                await control.ChannelBarrierAsync(1, key, cancellationToken);
                if (held.IsCompleted) throw new InvalidOperationException("The fault request did not remain in flight.");
                if (cycle == 1) pending.Cancel();
                else await AbortChannelAsync(cancellationToken);
                var rejected = false;
                try { await held.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken); }
                catch (OperationCanceledException) when (pending.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { rejected = true; }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is ServiceResultException or System.IO.IOException or ObjectDisposedException)
                { rejected = true; }
                if (!rejected) throw new InvalidOperationException("The interrupted in-flight request unexpectedly succeeded.");
                await control.ChannelBarrierAsync(3, key, cancellationToken);
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await control.ChannelBarrierAsync(2, key, cleanup.Token); }
                finally
                {
                    pending.Cancel();
                    try { await held.WaitAsync(cleanup.Token); }
                    catch (Exception error) when (error is OperationCanceledException or ServiceResultException or System.IO.IOException or ObjectDisposedException) { }
                }
            }
            if (cycle != 1)
            {
                _discovery!.Dispose();
                _discovery = null;
                await ReopenSessionChannelAsync(cancellationToken);
                if (_token != token) throw new InvalidOperationException("Fault recovery replaced the original session.");
                if (recoverOwnedSession != null) await recoverOwnedSession(cancellationToken);
            }
        }
    }

    /// <summary>在创建短寿命资源前完成控制通道握手，控制会话沿用所属客户端的固定身份。</summary>
    private async ValueTask PrepareFaultControlAsync(CancellationToken cancellationToken)
    {
        if (_faultControl != null) return;
        _faultControl = new ReferenceClient("Read", 1, _settings, _clientIndex);
        await _faultControl.ConnectAsync(_endpoint!, cancellationToken);
    }
    /// <summary>反向监听在重连期间保留，由宿主结束时统一关闭。</summary>
    private ReverseConnectManager? _reverseManager;

    /// <summary>等待官方真实令牌激活事件，核对前后身份后才释放旧代次在途请求。</summary>
    private async ValueTask TokenOverlapAsync(int iteration, CancellationToken cancellationToken)
    {
        var channel = (TcpTransportChannel)_discovery!.TransportChannel;
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = channel.CurrentToken.TokenId;
        /// <summary>只有原代次被真实新令牌替换才推进在途请求。</summary>
        void Activated(ITransportChannel _, ChannelToken? current, ChannelToken? previous)
        {
            if (previous?.TokenId == old && current != null && current.TokenId != old) renewed.TrySetResult();
        }
        channel.OnTokenActivated += Activated;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var held = ChannelBarrierAsync(0, iteration, pending.Token).AsTask();
        Exception? failure = null;
        try
        {
            await ChannelBarrierAsync(1, iteration, cancellationToken);
            if (held.IsCompleted) throw new InvalidOperationException("The request was not held across renewal.");
            await renewed.Task.WaitAsync(cancellationToken);
            await ReadValuesAsync(0, 0, cancellationToken);
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            channel.OnTokenActivated -= Activated;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await ChannelBarrierAsync(2, iteration, cleanup.Token);
                await held.WaitAsync(cleanup.Token);
            }
            catch when (failure != null) { }
            finally
            {
                pending.Cancel();
                _ = held.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    /// <summary>官方完整 Call 请求和响应验证与另一端相同的业务屏障。</summary>
    private async ValueTask ChannelBarrierAsync(int operation, int iteration, CancellationToken cancellationToken)
    {
        var response = (CallResponse)await _discovery!.TransportChannel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(),
            MethodsToCall = new[] { new CallMethodRequest
            {
                ObjectId = _calculator,
                MethodId = new NodeId(FanoutContract.OwnedName(ChannelBarrier.MethodName, _clientIndex), _calculator.NamespaceIndex),
                InputArguments = new[] { Variant.From(operation), Variant.From(iteration) }
            } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1)
            throw new InvalidOperationException("The channel barrier response is incomplete.");
        Good(response.Results[0].StatusCode);
        if (response.Results[0].OutputArguments.Count != 1 || response.Results[0].OutputArguments[0].GetInt32() != iteration)
            throw new InvalidOperationException("The channel barrier returned an incorrect result.");
    }

    /// <summary>使用官方监听器接收 RHE，再由官方传输通道完成 HEL 与 OPN。</summary>
    private async ValueTask OpenReverseChannelAsync(TcpTransportChannel channel, TransportChannelSettings settings, CancellationToken cancellationToken)
    {
        if (_reverseManager == null)
        {
            _reverseManager = new ReverseConnectManager(new ReferenceTelemetry());
            await _reverseManager.StartServiceAsync(new ReverseConnectClientConfiguration
            {
                ClientEndpoints = new[] { new ReverseConnectClientEndpoint { EndpointUrl = ChannelContract.ReverseEndpoint(_clientIndex) } }
            }, cancellationToken);
        }
        var connection = await _reverseManager.WaitForConnectionAsync(new Uri(_endpoint!), TransportContract.ServerUri, cancellationToken);
        await channel.OpenAsync(connection, settings, cancellationToken);
    }

    /// <summary>直接中断字节载体，不发送 CloseSecureChannel 或 CloseSession。</summary>
    private async ValueTask AbortChannelAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var channel = _discovery!.TransportChannel;
        if (channel is UaSCUaBinaryTransportChannel binary) binary.Transport!.Close();
        else await channel.CloseAsync(cancellationToken);
    }
    /// <summary>同一安全端点用于独立通道和恢复，不回退到发现通道的安全模式。</summary>
    private async ValueTask<DiscoveryClient> OpenBenchmarkChannelAsync(CancellationToken cancellationToken,
        Opc.Ua.Security.Certificates.Certificate? applicationCertificate = null)
    {
        var telemetry = new ReferenceTelemetry();
        ITransportChannel channel = HostingContract.Scheme == "wss" ? new WssTransportChannel(telemetry)
            : HostingContract.Scheme == "https" ? new HttpsTransportChannel("https", telemetry)
            : new TcpTransportChannel(telemetry);
        try
        {
            var settings = new TransportChannelSettings
            {
                Description = _selectedEndpoint ?? new EndpointDescription
                {
                    EndpointUrl = _endpoint!,
                    SecurityMode = MessageSecurityMode.None,
                    SecurityPolicyUri = SecurityPolicies.None,
                    TransportProfileUri = HostingContract.Scheme == "wss" ? Profiles.UaWssTransport : Profiles.HttpsBinaryTransport
                },
                Configuration = _configuration!,
                Factory = EncodeableFactory.Create()
            };
            if (_security != null)
            {
                settings.ClientCertificate = (applicationCertificate ?? _security.LocalCertificate).AddRef();
                settings.ServerCertificate = _security.PeerCertificate.AddRef();
                settings.CertificateValidator = _application!.ApplicationConfiguration!.CertificateManager;
            }
            if (_workload is "ReverseConnect" or "ReverseConnectRecovery")
                await OpenReverseChannelAsync((TcpTransportChannel)channel, settings, cancellationToken);
            else await ((ISecureChannel)channel).OpenAsync(new Uri(_endpoint!), settings, cancellationToken);
            if (channel is HttpsTransportChannel https)
                https.RequireServerCertificateValidation(ByteString.Create(_security!.PeerCertificate.RawData));
            return await DiscoveryClient.CreateAsync(channel, telemetry, ct: cancellationToken);
        }
        catch { channel.Dispose(); throw; }
    }

    /// <summary>以最近一次挑战重新签名并激活原令牌，用户名和证书证明均重新生成。</summary>
    private async ValueTask ReopenSessionChannelAsync(CancellationToken cancellationToken)
    {
        _discovery = await OpenBenchmarkChannelAsync(cancellationToken);
        var channel = _discovery.TransportChannel;
        var user = _security == null
            ? (new ExtensionObject(new AnonymousIdentityToken { PolicyId = _userPolicy!.PolicyId }), new SignatureData())
            : await _security.CreateUserTokenAsync(_userPolicy!, _serverNonce,
                _application!.ApplicationConfiguration!, channel.MessageContext, cancellationToken);
        var signature = _security == null ? new SignatureData()
            : SecurityPolicies.Default.CreateSignatureData(_settings.PolicyUri, _security.LocalCertificate,
                Utils.Append(_security.PeerCertificate.RawData, _serverNonce.ToArray()));
        var activated = (ActivateSessionResponse)await channel.SendRequestAsync(new ActivateSessionRequest
        {
            RequestHeader = Header(),
            ClientSignature = signature,
            UserIdentityToken = user.Item1,
            UserTokenSignature = user.Item2
        }, cancellationToken);
        Good(activated.ResponseHeader.ServiceResult);
        _serverNonce = activated.ServerNonce;
    }

    /// <summary>逐次执行实际握手拒绝、原通道故障或反向通道恢复，最后消费完整读取。</summary>
    private async ValueTask ChannelWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        if (_workload is "FoundationTcp" or "FoundationTcpRecovery")
            await ChannelContract.RejectMalformedAsync(_endpoint!, iteration, cancellationToken);
        if (_workload == "TokenOverlap")
        {
            await TokenOverlapAsync(iteration, cancellationToken);
            return;
        }
        if (_workload is "FoundationTcpRecovery" or "ReverseConnect" or "ReverseConnectRecovery" or "ChannelFaultRecovery")
        {
            var token = _token;
            if (_workload == "ChannelFaultRecovery") await AbortChannelAsync(cancellationToken);
            else await _discovery!.TransportChannel.CloseAsync(cancellationToken);
            _discovery!.Dispose();
            _discovery = null;
            await ReopenSessionChannelAsync(cancellationToken);
            if (_token != token) throw new InvalidOperationException("Channel recovery replaced the original session.");
        }
        await ReadValuesAsync(0, 0, cancellationToken);
    }
}
