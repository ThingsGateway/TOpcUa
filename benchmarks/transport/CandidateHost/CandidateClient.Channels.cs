using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>真实通道握手、反向接入与原会话恢复负载。</summary>
internal sealed partial class CandidateClient
{
    /// <summary>每个完整操作最多注入一次故障，续点和订阅在取得资源后才触发。</summary>
    private bool _faultPending;

    /// <summary>控制会话拥有独立连接，业务载体断开后仍可检查提交结果和释放屏障。</summary>
    private CandidateClient? _faultControl;

    /// <summary>屏障序号跨预热和采样递增，取消的迟到响应不能匹配下一次请求。</summary>
    private int _faultSequence;
    /// <summary>WSS 连接及其恢复工厂借用同一信任叶，直到所有通道退场后才释放。</summary>
    private System.Security.Cryptography.X509Certificates.X509Certificate2? _tlsTrusted;

    /// <summary>断开底层载体后先验证旧请求失败，再以原令牌恢复并核对完整业务读取。</summary>
    private async ValueTask InjectFaultAsync(CancellationToken cancellationToken, Func<CancellationToken, ValueTask>? recoverOwnedSession = null)
    {
        if (!_faultPending) return;
        _faultPending = false;
        var endpoint = _client.Endpoint!.AbsoluteUri;
        await PrepareFaultControlAsync(cancellationToken);
        // 控制会话跨业务连接重建保持不变，初始化之后不再读取可空字段。
        var control = _faultControl!;
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var key = checked(++_faultSequence);
            var token = _client.AuthenticationToken;
            using var recovery = _client.CaptureSessionRecovery();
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
                catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is UaException or System.IO.IOException or ObjectDisposedException)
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
                    catch (Exception error) when (error is OperationCanceledException or UaException or System.IO.IOException or ObjectDisposedException) { }
                }
            }
            if (cycle != 1)
            {
                await _client.DisposeAsync();
                _client = _security?.CreateClient() ?? new UaClient { ApplicationUri = TransportContract.ClientUri, RequestedSessionTimeout = TransportContract.SessionTimeout, OperationTimeout = TransportContract.OperationTimeout };
                await OpenBenchmarkChannelAsync(_client, endpoint, cancellationToken);
                await _client.RecoverSessionAsync(recovery, cancellationToken);
                if (_client.AuthenticationToken != token) throw new InvalidOperationException("Fault recovery replaced the original session.");
                if (recoverOwnedSession != null) await recoverOwnedSession(cancellationToken);
            }
        }
        if (_modelLoader != null)
        {
            _modelLoader.Dispose();
            _modelLoader = new UaComplexTypeLoader(_client);
            await DiscoverModelAsync(cancellationToken);
        }
    }

    /// <summary>在创建短寿命资源前完成控制通道握手，避免握手耗时占用被测会话期限。</summary>
    private async ValueTask PrepareFaultControlAsync(CancellationToken cancellationToken)
    {
        if (_faultControl != null) return;
        _faultControl = new CandidateClient("Read", 1, _settings, _clientIndex);
        await _faultControl.ConnectAsync(_client.Endpoint!.AbsoluteUri, cancellationToken);
    }
    /// <summary>只关闭底层字节连接，保留尚未关闭的服务器会话用于真实断线恢复。</summary>
    private async ValueTask AbortChannelAsync(CancellationToken cancellationToken)
        => await _client.Channel!.CloseAsync("Injected transport interruption.", cancellationToken);
    /// <summary>反向监听器由本客户端独占，存活到已接受的通道退出。</summary>
    private UaReverseConnectListener? _reverseListener;

    /// <summary>先确认旧请求已进入，再真实续期，释放后核对旧请求及新请求的完整结果。</summary>
    private async ValueTask TokenOverlapAsync(int iteration, CancellationToken cancellationToken)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var held = ChannelBarrierAsync(0, iteration, pending.Token).AsTask();
        Exception? failure = null;
        try
        {
            await ChannelBarrierAsync(1, iteration, cancellationToken);
            if (held.IsCompleted) throw new InvalidOperationException("The request was not held across renewal.");
            await _client.RenewSecureChannelAsync(cancellationToken);
            await ReadValuesAsync(0, 0, cancellationToken);
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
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

    /// <summary>控制消息也通过产品 Call 服务，不能绕过通道发送进程内信号。</summary>
    private async ValueTask ChannelBarrierAsync(int operation, int iteration, CancellationToken cancellationToken)
    {
        var response = await _client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = _calculator,
            MethodId = new UaNodeId(FanoutContract.OwnedName(ChannelBarrier.MethodName, _clientIndex), _calculator.NamespaceIndex),
            InputArguments = new[] { UaVariant.FromInt32(operation), UaVariant.FromInt32(iteration) }
        } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 })
            throw new InvalidOperationException("The channel barrier response is incomplete.");
        // 取消在途 Call 时服务器可以按方法返回坏状态，仍应作为协议拒绝交给故障合同判断。
        Good(response.Results[0].StatusCode);
        if (response.Results[0].OutputArguments is not { Length: 1 } output || output[0].GetInt32() != iteration)
            throw new InvalidOperationException($"The channel barrier returned an incorrect result for operation {operation}, iteration {iteration}.");
    }

    /// <summary>按选定方向建立真实连接，恢复时仍使用原安全配置。</summary>
    private async ValueTask OpenBenchmarkChannelAsync(UaClient client, string endpoint, CancellationToken cancellationToken)
    {
        if (_workload is "ReverseConnect" or "ReverseConnectRecovery")
        {
            if (_reverseListener == null)
            {
                _reverseListener = new UaReverseConnectListener();
                await _reverseListener.StartAsync(ChannelContract.ReverseEndpoint(_clientIndex), cancellationToken);
            }
            await client.ConnectReverseAsync(_reverseListener, endpoint, TransportContract.ServerUri, cancellationToken);
        }
        else if (new Uri(endpoint).Scheme is "wss" or "opc.wss")
        {
            _tlsTrusted ??= HostingContract.LoadCertificate(true, false);
            await client.ConnectWebSocketAsync(endpoint, new UaWebSocketClientOptions { TrustedRoot = _tlsTrusted }, cancellationToken);
        }
        else await client.ConnectAsync(endpoint, cancellationToken);
    }

    /// <summary>坏连接必须准确拒绝；反向链路及重连均在原会话上验证业务可用性。</summary>
    private async ValueTask ChannelWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        if (_workload is "FoundationTcp" or "FoundationTcpRecovery")
            await ChannelContract.RejectMalformedAsync(_client.Endpoint!.AbsoluteUri, iteration, cancellationToken);
        if (_workload == "TokenOverlap")
        {
            await TokenOverlapAsync(iteration, cancellationToken);
            return;
        }
        if (_workload is "FoundationTcpRecovery" or "ReverseConnect" or "ReverseConnectRecovery" or "ChannelFaultRecovery")
        {
            var token = _client.AuthenticationToken;
            var endpoint = _client.Endpoint!.AbsoluteUri;
            using var recovery = _client.CaptureSessionRecovery();
            if (_workload == "ChannelFaultRecovery") await AbortChannelAsync(cancellationToken);
            await _client.DisposeAsync();
            _client = _security?.CreateClient() ?? new UaClient { ApplicationUri = TransportContract.ClientUri, RequestedSessionTimeout = TransportContract.SessionTimeout, OperationTimeout = TransportContract.OperationTimeout };
            await OpenBenchmarkChannelAsync(_client, endpoint, cancellationToken);
            await _client.RecoverSessionAsync(recovery, cancellationToken);
            if (_client.AuthenticationToken != token)
                throw new InvalidOperationException("Channel recovery replaced the original session.");
        }
        await ReadValuesAsync(0, 0, cancellationToken);
    }
}
